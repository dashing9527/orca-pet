using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace OrcaPet.Core
{
    /// <summary>
    /// Watches the plugin-written state.json file for instant event-driven updates.
    /// </summary>
    public class StateFileWatcher : IDisposable
    {
        private readonly string _filePath;
        private readonly string _dismissedFailuresPath;
        private FileSystemWatcher _watcher;
        private Timer _debounceTimer;
        private Timer _dismissedDebounceTimer;
        private bool _disposed;

        public event Action<PollSnapshot> StateUpdated;
        public event Action DismissedFailuresChanged;

        public string FilePath => _filePath;
        public string DismissedFailuresFilePath => _dismissedFailuresPath;
        public DateTime LastPluginWriteUtc { get; private set; } = DateTime.MinValue;

        public StateFileWatcher(string stateFilePath)
        {
            _filePath = ResolveStatePath(stateFilePath);
            _dismissedFailuresPath = DismissedFailureStore.ResolvePath(_filePath);
        }

        public static string ResolveStatePath(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured))
                return configured.Trim();

            string baseDir = RuntimeLogger.GetBaseDirectory();
            var dir = new DirectoryInfo(baseDir);
            if (dir.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) && dir.Parent != null)
                return Path.Combine(dir.Parent.FullName, "state.json");
            return Path.Combine(baseDir, "state.json");
        }

        public void Start()
        {
            try
            {
                string dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                _debounceTimer = new Timer(OnDebounceTick, null, Timeout.Infinite, Timeout.Infinite);
                _dismissedDebounceTimer = new Timer(OnDismissedDebounceTick, null, Timeout.Infinite, Timeout.Infinite);
                _watcher = new FileSystemWatcher(dir)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                _watcher.Changed += OnFsEvent;
                _watcher.Created += OnFsEvent;
                _watcher.Renamed += OnFsRenamed;
            }
            catch { }
        }

        private void OnFsEvent(object sender, FileSystemEventArgs e)
        {
            if (IsTargetFile(e.FullPath)) ScheduleRead();
            else if (IsDismissedFailuresFile(e.FullPath)) ScheduleDismissedRead();
        }

        private void OnFsRenamed(object sender, RenamedEventArgs e)
        {
            if (IsTargetFile(e.FullPath)) ScheduleRead();
            else if (IsDismissedFailuresFile(e.FullPath)) ScheduleDismissedRead();
        }

        private bool IsTargetFile(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(path), Path.GetFullPath(_filePath), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private bool IsDismissedFailuresFile(string path)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(_dismissedFailuresPath)) return false;
            try
            {
                return string.Equals(Path.GetFullPath(path), Path.GetFullPath(_dismissedFailuresPath), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private void ScheduleRead()
        {
            if (_disposed || _debounceTimer == null) return;
            try { _debounceTimer.Change(120, Timeout.Infinite); } catch { }
        }

        private void ScheduleDismissedRead()
        {
            if (_disposed || _dismissedDebounceTimer == null) return;
            try { _dismissedDebounceTimer.Change(120, Timeout.Infinite); } catch { }
        }

        private void OnDebounceTick(object state)
        {
            if (_disposed) return;
            PollSnapshot snap = TryReadSnapshot();
            if (snap != null) StateUpdated?.Invoke(snap);
        }

        private void OnDismissedDebounceTick(object state)
        {
            if (_disposed) return;
            DismissedFailuresChanged?.Invoke();
        }

        public PollSnapshot TryReadSnapshot()
        {
            if (!File.Exists(_filePath)) return null;

            string json = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    json = sr.ReadToEnd();
                    break;
                }
                catch
                {
                    Thread.Sleep(40);
                }
            }

            if (string.IsNullOrWhiteSpace(json)) return null;

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                var snap = new PollSnapshot
                {
                    Connected = true,
                    FromPlugin = true,
                    PolledAt = DateTime.Now,
                    TotalWorktrees = GetInt(root, "totalWorktrees")
                };

                long updatedMs = GetLong(root, "updatedAt");
                if (updatedMs > 0)
                {
                    DateTime utc = DateTimeOffset.FromUnixTimeMilliseconds(updatedMs).UtcDateTime;
                    LastPluginWriteUtc = utc;
                    snap.PolledAt = utc.ToLocalTime();
                }
                else
                {
                    LastPluginWriteUtc = File.GetLastWriteTimeUtc(_filePath);
                }

                if (root.TryGetProperty("activeItems", out JsonElement list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement d in list.EnumerateArray())
                    {
                        if (d.ValueKind != JsonValueKind.Object) continue;
                        var actItem = new ActiveTaskItem
                        {
                            Id = GetStr(d, "id"),
                            WorkspaceName = GetStr(d, "workspaceName"),
                            BotName = GetStr(d, "botName"),
                            HostId = GetStr(d, "hostId"),
                            HostLabel = GetStr(d, "hostLabel"),
                            HasUnread = GetBool(d, "hasUnread"),
                            AgentType = GetStr(d, "agentType"),
                            State = GetStr(d, "state"),
                            Title = TextCleaner.Clean(GetStr(d, "title"), 64),
                            ToolName = GetStr(d, "toolName"),
                            LastAction = TextCleaner.Clean(GetStr(d, "lastAction"), 56),
                            WorktreeId = GetStr(d, "worktreeId"),
                            StartedAt = GetLong(d, "startedAt"),
                            UpdatedAt = GetLong(d, "updatedAt"),
                            LastActivityAt = GetLong(d, "lastActivityAt")
                        };

                        if (d.TryGetProperty("recentActions", out JsonElement recent) && recent.ValueKind == JsonValueKind.Array)
                        {
                            int added = 0;
                            foreach (JsonElement r in recent.EnumerateArray())
                            {
                                if (added >= 3) break;
                                string line = TextCleaner.Clean(r.ToString(), 56);
                                if (!string.IsNullOrEmpty(line))
                                {
                                    actItem.RecentActions.Add(line);
                                    added++;
                                }
                            }
                        }
                        snap.ActiveItems.Add(actItem);
                    }
                }

                if (root.TryGetProperty("lastEvent", out JsonElement ev) && ev.ValueKind == JsonValueKind.Object)
                {
                    snap.LastEvent = new StateEventInfo
                    {
                        Id = GetStr(ev, "id"),
                        Type = GetStr(ev, "type"),
                        WorkspaceName = GetStr(ev, "workspaceName"),
                        AgentType = GetStr(ev, "agentType"),
                        ToolName = GetStr(ev, "toolName"),
                        Title = GetStr(ev, "title"),
                        At = GetLong(ev, "at")
                    };
                }

                if (root.TryGetProperty("attention", out JsonElement att) && att.ValueKind == JsonValueKind.Object)
                {
                    snap.Attention.UnreadCount = GetInt(att, "unreadCount");
                    if (att.TryGetProperty("needsYou", out JsonElement nyList) && nyList.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement d in nyList.EnumerateArray())
                        {
                            if (d.ValueKind != JsonValueKind.Object) continue;
                            snap.Attention.NeedsYou.Add(new NeedsYouItem
                            {
                                Id = GetStr(d, "id"),
                                Number = GetInt(d, "number"),
                                Title = GetStr(d, "title"),
                                Status = GetStr(d, "status")
                            });
                        }
                    }
                    if (att.TryGetProperty("permissionItems", out JsonElement permList) && permList.ValueKind == JsonValueKind.Array)
                    {
                        int pCount = 0;
                        foreach (JsonElement p in permList.EnumerateArray())
                        {
                            if (pCount == 0 && p.ValueKind == JsonValueKind.Object)
                            {
                                snap.Attention.FirstPermissionWorktreeId = GetStr(p, "workspaceId");
                                snap.Attention.FirstPermissionWorkspace = GetStr(p, "workspaceName");
                            }
                            pCount++;
                        }
                        snap.Attention.PermissionCount = pCount;
                    }
                }

                if (root.TryGetProperty("failedItems", out JsonElement failList) && failList.ValueKind == JsonValueKind.Array)
                {
                    int fCount = 0;
                    foreach (JsonElement f in failList.EnumerateArray())
                    {
                        if (fCount >= 3) break;
                        if (f.ValueKind != JsonValueKind.Object) continue;
                        snap.FailedItems.Add(new FailedTaskItem
                        {
                            Id = GetStr(f, "id"),
                            WorkspaceName = GetStr(f, "workspaceName"),
                            AgentType = GetStr(f, "agentType"),
                            WorktreeId = GetStr(f, "worktreeId"),
                            ErrorSummary = TextCleaner.Clean(GetStr(f, "errorSummary"), 64),
                            HostLabel = GetStr(f, "hostLabel"),
                            At = GetLong(f, "at")
                        });
                        fCount++;
                    }
                }

                if (root.TryGetProperty("remoteOffline", out JsonElement offList) && offList.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement o in offList.EnumerateArray())
                    {
                        string host = o.ToString().Trim();
                        if (!string.IsNullOrEmpty(host)) snap.RemoteOffline.Add(host);
                    }
                }

                if (root.TryGetProperty("dailyReport", out JsonElement rep) && rep.ValueKind == JsonValueKind.Object)
                {
                    snap.DailyReport = new DailyReportInfo
                    {
                        Date = GetStr(rep, "date"),
                        StartedCount = GetInt(rep, "startedCount"),
                        CompletedCount = GetInt(rep, "completedCount"),
                        FailedCount = GetInt(rep, "failedCount"),
                        TotalDurationMs = GetLong(rep, "totalDurationMs")
                    };
                }

                return snap;
            }
            catch
            {
                return null;
            }
        }

        public bool IsPluginActiveRecently(int maxAgeSeconds)
        {
            if (LastPluginWriteUtc == DateTime.MinValue) return false;
            return (DateTime.UtcNow - LastPluginWriteUtc).TotalSeconds <= maxAgeSeconds;
        }

        private static string GetStr(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined)
                return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.ToString();
            return "";
        }

        private static bool GetBool(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && (el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False))
                return el.GetBoolean();
            return false;
        }

        private static int GetInt(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt32(out int v)) return v;
                if (el.TryGetDouble(out double d)) return (int)d;
            }
            return 0;
        }

        private static long GetLong(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out long v)) return v;
                if (el.TryGetDouble(out double d)) return (long)d;
            }
            return 0;
        }

        public void Dispose()
        {
            _disposed = true;
            try
            {
                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                }
                _debounceTimer?.Dispose();
                _dismissedDebounceTimer?.Dispose();
            }
            catch { }
        }
    }
}
