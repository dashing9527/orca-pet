using System;
using System.Collections.Generic;

namespace OrcaPet.Core
{
    public class ToastNotification
    {
        public string EventType { get; set; }
        public string WorkspaceName { get; set; }
        public string AgentLabel { get; set; }
        public string ToolName { get; set; }
        public string Detail { get; set; }
        public string WorktreeId { get; set; }
    }

    /// <summary>
    /// Shared cross-platform business state machine for Orca Pet:
    /// event/snapshot diffing, toast throttling & DND summary, needs-you & unread mirroring,
    /// stuck-task alert, celebration/error triggers, and auto-switch skin dwell scheduling.
    /// </summary>
    public class PetController
    {
        private readonly AppSettings _settings;
        private readonly SkinManager _skinManager;
        private readonly string _dismissedFailuresPath;
        private readonly PetMoodEngine _moodEngine = new PetMoodEngine();

        private bool _hasInitialBaseline;
        private int _prevRunningCount;
        private string _lastHandledEventId;
        private DateTime _lastToastShownUtc = DateTime.MinValue;
        private string _lastToastDedupeKey = "";
        private readonly Dictionary<string, ActiveTaskItem> _previousActiveMap = new Dictionary<string, ActiveTaskItem>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dismissedNeedsYou = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<NeedsYouItem> _currentActiveNeedsYou = new List<NeedsYouItem>();
        private readonly HashSet<string> _alertedStuckIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dismissedFailedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<DismissedFailureRecord> _dismissedFailureRecords = new List<DismissedFailureRecord>();
        private readonly Dictionary<string, DateTime> _recentErrorAlerts = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        private int _missedDndStarted;
        private int _missedDndFinished;
        private int _missedDndErrors;
        private bool _isPetHovered;
        private string _currentPermissionSig = "";
        private string _dismissedPermissionSig = "";

        public PollSnapshot LatestSnapshot { get; private set; }
        public PetMoodEngine MoodEngine => _moodEngine;
        public PetMoodSnapshot CurrentMood => _moodEngine.Current;
        public IReadOnlyList<NeedsYouItem> CurrentActiveNeedsYou => _currentActiveNeedsYou;
        public IReadOnlyList<FailedTaskItem> CurrentVisibleFailedItems => GetVisibleFailedItems(LatestSnapshot);
        public int CurrentWaitingConfirmCount { get; private set; }
        public bool HasWaitingConfirm => CurrentWaitingConfirmCount > 0;
        public string CurrentWaitingConfirmSummary { get; private set; } = "";
        public string CurrentWaitingConfirmWorktreeId { get; private set; } = "";
        public bool HasMissedDndEvents => (_missedDndStarted + _missedDndFinished + _missedDndErrors) > 0;

        public event Action<ToastNotification> ToastRequested;
        public event Action<int, string> PinnedNeedsYouRequested;
        public event Action<int, string, string, bool> PinnedConfirmRequested;
        public event Action ClearPinnedNeedsYouRequested;
        public event Action<bool, int> AttentionVisualChanged;
        public event Action CelebrateRequested;
        public event Action ErrorShakeRequested;
        public event Action<string> PersistenceWarningRequested;

        public PetController(AppSettings settings, SkinManager skinManager)
            : this(settings, skinManager, null)
        {
        }

        public PetController(AppSettings settings, SkinManager skinManager, string dismissedFailuresPath)
        {
            _settings = settings;
            _skinManager = skinManager;
            _dismissedFailuresPath = dismissedFailuresPath;

            if (!string.IsNullOrWhiteSpace(settings.DismissedNeedsYou))
            {
                string[] parts = settings.DismissedNeedsYou.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string id = parts[i].Trim();
                    if (!string.IsNullOrEmpty(id)) _dismissedNeedsYou.Add(id);
                }
            }

            if (!string.IsNullOrWhiteSpace(_dismissedFailuresPath))
            {
                ReloadDismissedFailures();
            }
        }

        public IReadOnlyList<FailedTaskItem> GetVisibleFailedItems(PollSnapshot snap)
        {
            var visible = new List<FailedTaskItem>();
            if (snap?.FailedItems == null) return visible;
            for (int i = 0; i < snap.FailedItems.Count; i++)
            {
                FailedTaskItem item = snap.FailedItems[i];
                if (item == null) continue;
                string key = ResolveFailureKey(item);
                if (!string.IsNullOrEmpty(key) && _dismissedFailedIds.Contains(key)) continue;
                visible.Add(item);
            }
            return visible;
        }

        public bool IsFailedItemDismissed(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return false;
            return _dismissedFailedIds.Contains(id.Trim());
        }

        public bool DismissFailedItem(FailedTaskItem item)
        {
            if (item == null) return false;
            string key = ResolveFailureKey(item);
            if (string.IsNullOrEmpty(key)) return false;
            bool added = _dismissedFailedIds.Add(key);
            if (!added) return false;

            var record = new DismissedFailureRecord
            {
                Id = key,
                WorkspaceName = item.WorkspaceName ?? "",
                WorktreeId = item.WorktreeId ?? "",
                ErrorSummary = item.ErrorSummary ?? "",
                At = item.At,
                DismissedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            _dismissedFailureRecords.Insert(0, record);
            PersistDismissedFailures(new List<DismissedFailureRecord> { record });
            return true;
        }

        public bool DismissAllFailedItems()
        {
            IReadOnlyList<FailedTaskItem> visible = CurrentVisibleFailedItems;
            if (visible.Count == 0) return false;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var additions = new List<DismissedFailureRecord>();
            for (int i = 0; i < visible.Count; i++)
            {
                FailedTaskItem item = visible[i];
                string key = ResolveFailureKey(item);
                if (string.IsNullOrEmpty(key)) continue;
                if (_dismissedFailedIds.Add(key))
                {
                    var record = new DismissedFailureRecord
                    {
                        Id = key,
                        WorkspaceName = item.WorkspaceName ?? "",
                        WorktreeId = item.WorktreeId ?? "",
                        ErrorSummary = item.ErrorSummary ?? "",
                        At = item.At,
                        DismissedAt = nowMs
                    };
                    _dismissedFailureRecords.Insert(0, record);
                    additions.Add(record);
                }
            }
            if (additions.Count > 0)
            {
                PersistDismissedFailures(additions);
                return true;
            }
            return false;
        }

        public bool ReloadDismissedFailures()
        {
            if (string.IsNullOrWhiteSpace(_dismissedFailuresPath)) return false;
            List<DismissedFailureRecord> loaded = DismissedFailureStore.Load(_dismissedFailuresPath);
            if (loaded == null) return false;

            return ApplyLoadedDismissedRecords(loaded);
        }

        private bool ApplyLoadedDismissedRecords(List<DismissedFailureRecord> loaded)
        {
            var nextIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < loaded.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(loaded[i].Id))
                    nextIds.Add(loaded[i].Id.Trim());
            }

            bool changed = nextIds.Count != _dismissedFailedIds.Count || !nextIds.SetEquals(_dismissedFailedIds);
            _dismissedFailedIds.Clear();
            foreach (string id in nextIds) _dismissedFailedIds.Add(id);
            _dismissedFailureRecords.Clear();
            _dismissedFailureRecords.AddRange(loaded);
            return changed;
        }

        private bool PersistDismissedFailures(IReadOnlyList<DismissedFailureRecord> additions)
        {
            if (string.IsNullOrWhiteSpace(_dismissedFailuresPath)) return true;
            if (DismissedFailureStore.MergeAndSave(_dismissedFailuresPath, additions, out List<DismissedFailureRecord> merged))
            {
                if (merged != null) ApplyLoadedDismissedRecords(merged);
                return true;
            }
            PersistenceWarningRequested?.Invoke("已看状态未能持久化，请检查磁盘或文件权限");
            return false;
        }

        private static string ResolveFailureKey(FailedTaskItem item)
        {
            if (item == null) return "";
            if (!string.IsNullOrWhiteSpace(item.Id)) return item.Id.Trim();
            string ws = item.WorktreeId ?? item.WorkspaceName ?? "";
            return $"{ws}:{item.At}:{item.ErrorSummary ?? ""}";
        }

        public bool IsInDnd()
        {
            if (_settings.ManualDnd) return true;
            if (_settings.AutoDndFullscreen && PlatformInterop.IsFullscreenOrPresentationMode()) return true;
            return false;
        }

        public void FlushDndSummaryIfReady(bool isBubbleVisible, bool isPetVisible)
        {
            if (IsInDnd() || !HasMissedDndEvents || isBubbleVisible || !isPetVisible) return;

            var parts = new List<string>();
            if (_missedDndStarted > 0) parts.Add("新开始 " + _missedDndStarted);
            if (_missedDndFinished > 0) parts.Add("完成 " + _missedDndFinished);
            if (_missedDndErrors > 0) parts.Add("报错/提醒 " + _missedDndErrors);
            _missedDndStarted = 0;
            _missedDndFinished = 0;
            _missedDndErrors = 0;

            ToastRequested?.Invoke(new ToastNotification
            {
                EventType = "summary",
                WorkspaceName = "Orca",
                AgentLabel = "",
                ToolName = "",
                Detail = string.Join(" · ", parts)
            });
        }

        public PetMoodSnapshot AdvanceMood(DateTime? utcNow = null) =>
            _moodEngine.Tick(utcNow ?? DateTime.UtcNow);

        public PetMoodSnapshot SetPetHovered(bool hovered, DateTime? utcNow = null)
        {
            _isPetHovered = hovered;
            return _moodEngine.SetHovered(hovered, utcNow ?? DateTime.UtcNow);
        }

        public PetMoodSnapshot NotifyUserInteraction(DateTime? utcNow = null) =>
            _moodEngine.RecordUserTouch(utcNow ?? DateTime.UtcNow);

        /// <summary>
        /// Resolves the most relevant worktree for quick-jump interaction:
        /// permission worktree > needsYou (returns null so caller focuses Orca without guessing) >
        /// visible failed task > most recent running task.
        /// </summary>
        public string ResolveMostRelevantWorktreeId()
        {
            PollSnapshot snap = LatestSnapshot;
            if (snap == null) return null;

            if ((snap.Attention?.PermissionCount ?? 0) > 0)
            {
                // Permission waiting with an empty worktree id does not belong to a specific worktree;
                // return null so caller focuses Orca directly instead of guessing a failed/running worktree.
                return !string.IsNullOrWhiteSpace(snap.Attention?.FirstPermissionWorktreeId)
                    ? snap.Attention.FirstPermissionWorktreeId.Trim()
                    : null;
            }

            if (_currentActiveNeedsYou.Count > 0)
            {
                // NeedsYou items are not tied to a specific worktree; focus Orca directly instead of guessing.
                return null;
            }

            IReadOnlyList<FailedTaskItem> visibleFailed = CurrentVisibleFailedItems;
            for (int i = 0; i < visibleFailed.Count; i++)
            {
                if (visibleFailed[i] != null && !string.IsNullOrWhiteSpace(visibleFailed[i].WorktreeId))
                    return visibleFailed[i].WorktreeId.Trim();
            }

            if (snap.ActiveItems != null && snap.ActiveItems.Count > 0)
            {
                ActiveTaskItem newest = null;
                for (int i = 0; i < snap.ActiveItems.Count; i++)
                {
                    ActiveTaskItem item = snap.ActiveItems[i];
                    if (item == null || string.IsNullOrWhiteSpace(item.WorktreeId)) continue;
                    if (newest == null || item.RecencyKey > newest.RecencyKey)
                        newest = item;
                }
                if (newest != null) return newest.WorktreeId.Trim();
            }

            return null;
        }

        public void DismissCurrentPinnedConfirm()
        {
            if (!string.IsNullOrEmpty(_currentPermissionSig))
                _dismissedPermissionSig = _currentPermissionSig;
            if (_currentActiveNeedsYou.Count > 0)
                DismissCurrentNeedsYou();
        }

        public void DismissCurrentNeedsYou()
        {
            for (int i = 0; i < _currentActiveNeedsYou.Count; i++)
            {
                if (!string.IsNullOrEmpty(_currentActiveNeedsYou[i].Id))
                    _dismissedNeedsYou.Add(_currentActiveNeedsYou[i].Id);
            }
            _currentActiveNeedsYou.Clear();
            _settings.DismissedNeedsYou = string.Join(",", _dismissedNeedsYou);
            RecomputeWaitingConfirm(LatestSnapshot);
            int unreadCount = LatestSnapshot?.Attention?.UnreadCount ?? 0;
            _moodEngine.ApplySnapshot(
                LatestSnapshot?.RunningCount ?? 0,
                CurrentWaitingConfirmCount,
                LatestSnapshot?.Connected ?? true,
                _isPetHovered,
                triggerCleanFinish: false,
                triggerError: false,
                DateTime.UtcNow);
            AttentionVisualChanged?.Invoke(HasWaitingConfirm, unreadCount);
        }

        public void ProcessSnapshot(PollSnapshot snap, bool isBubbleVisible, bool isPetVisible) =>
            ProcessSnapshot(snap, isBubbleVisible, isPetVisible, DateTime.UtcNow);

        public void ProcessSnapshot(PollSnapshot snap, bool isBubbleVisible, bool isPetVisible, DateTime utcNow)
        {
            if (snap == null) return;
            LatestSnapshot = snap;

            bool triggerCleanFinish = false;
            bool triggerError = false;

            if (_hasInitialBaseline && snap.Connected)
            {
                bool toastShown = false;

                if (snap.FromPlugin && snap.LastEvent != null && !string.IsNullOrEmpty(snap.LastEvent.Id)
                    && snap.LastEvent.Id != _lastHandledEventId)
                {
                    _lastHandledEventId = snap.LastEvent.Id;
                    string evType = (snap.LastEvent.Type ?? "").ToLowerInvariant();
                    if (evType == "error")
                    {
                        if (!ShouldSuppressErrorAlert(snap, snap.LastEvent))
                        {
                            triggerError = true;
                            ErrorShakeRequested?.Invoke();
                            string targetWt = snap.Attention?.FirstPermissionWorktreeId;
                            TryEmitToast(snap.LastEvent.Type, snap.LastEvent.WorkspaceName, snap.LastEvent.ShortAgentLabel,
                                snap.LastEvent.ToolName, snap.LastEvent.Title, targetWt, isBubbleVisible, isPetVisible);
                            toastShown = true;
                        }
                    }
                    else
                    {
                        string targetWt = snap.Attention?.FirstPermissionWorktreeId;
                        TryEmitToast(snap.LastEvent.Type, snap.LastEvent.WorkspaceName, snap.LastEvent.ShortAgentLabel,
                            snap.LastEvent.ToolName, snap.LastEvent.Title, targetWt, isBubbleVisible, isPetVisible);
                        toastShown = true;
                    }
                }

                if (!toastShown && !isBubbleVisible)
                {
                    ActiveTaskItem newlyStarted = null;
                    ActiveTaskItem toolChanged = null;
                    if (snap.ActiveItems != null)
                    {
                        for (int i = 0; i < snap.ActiveItems.Count; i++)
                        {
                            ActiveTaskItem cur = snap.ActiveItems[i];
                            if (string.IsNullOrEmpty(cur.Id)) continue;
                            if (!_previousActiveMap.TryGetValue(cur.Id, out ActiveTaskItem prev))
                            {
                                newlyStarted = cur;
                                break;
                            }
                            if (!string.IsNullOrWhiteSpace(cur.ToolName)
                                && !string.Equals(cur.ToolName, prev.ToolName, StringComparison.OrdinalIgnoreCase))
                            {
                                toolChanged = cur;
                            }
                        }
                    }

                    if (newlyStarted != null)
                    {
                        TryEmitToast("started", newlyStarted.WorkspaceName, newlyStarted.ShortAgentLabel,
                            newlyStarted.ToolName, newlyStarted.DisplaySubtitle, newlyStarted.WorktreeId, isBubbleVisible, isPetVisible);
                    }
                    else if (toolChanged != null)
                    {
                        TryEmitToast("progress", toolChanged.WorkspaceName, toolChanged.ShortAgentLabel,
                            toolChanged.ToolName, toolChanged.DisplaySubtitle, toolChanged.WorktreeId, isBubbleVisible, isPetVisible);
                    }
                    else
                    {
                        var currentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (snap.ActiveItems != null)
                        {
                            for (int i = 0; i < snap.ActiveItems.Count; i++)
                                if (!string.IsNullOrEmpty(snap.ActiveItems[i].Id)) currentIds.Add(snap.ActiveItems[i].Id);
                        }
                        foreach (var kv in _previousActiveMap)
                        {
                            if (!currentIds.Contains(kv.Key))
                            {
                                TryEmitToast("finished", kv.Value.WorkspaceName, kv.Value.ShortAgentLabel,
                                    "", kv.Value.Title, kv.Value.WorktreeId, isBubbleVisible, isPetVisible);
                                break;
                            }
                        }
                    }
                }

                bool wasError = snap.LastEvent != null && string.Equals(snap.LastEvent.Type, "error", StringComparison.OrdinalIgnoreCase);
                if (_prevRunningCount > 0 && snap.RunningCount == 0 && !wasError)
                {
                    triggerCleanFinish = true;
                    CelebrateRequested?.Invoke();
                }
            }
            else if (!_hasInitialBaseline && snap.Connected)
            {
                _hasInitialBaseline = true;
                if (snap.LastEvent != null && !string.IsNullOrEmpty(snap.LastEvent.Id))
                    _lastHandledEventId = snap.LastEvent.Id;
            }

            if (snap.Connected)
            {
                _prevRunningCount = snap.RunningCount;
                _previousActiveMap.Clear();
                if (snap.ActiveItems != null)
                {
                    for (int i = 0; i < snap.ActiveItems.Count; i++)
                    {
                        ActiveTaskItem it = snap.ActiveItems[i];
                        if (!string.IsNullOrEmpty(it.Id)) _previousActiveMap[it.Id] = it;
                    }
                }

                _currentActiveNeedsYou.Clear();
                if (snap.Attention?.NeedsYou != null)
                {
                    for (int i = 0; i < snap.Attention.NeedsYou.Count; i++)
                    {
                        NeedsYouItem ny = snap.Attention.NeedsYou[i];
                        if (!string.IsNullOrEmpty(ny.Id) && !_dismissedNeedsYou.Contains(ny.Id))
                            _currentActiveNeedsYou.Add(ny);
                    }
                }

                RecomputeWaitingConfirm(snap);

                int unreadCount = snap.Attention?.UnreadCount ?? 0;
                bool hasWaitingConfirm = HasWaitingConfirm;
                AttentionVisualChanged?.Invoke(hasWaitingConfirm, unreadCount);

                if (hasWaitingConfirm && !isBubbleVisible && !IsInDnd())
                {
                    bool isPermission = (snap.Attention?.PermissionCount ?? 0) > 0;
                    bool permissionToastDismissed = isPermission
                        && !string.IsNullOrEmpty(_currentPermissionSig)
                        && string.Equals(_currentPermissionSig, _dismissedPermissionSig, StringComparison.OrdinalIgnoreCase);

                    if (!permissionToastDismissed || _currentActiveNeedsYou.Count > 0)
                    {
                        bool showAsPermission = isPermission && !permissionToastDismissed;
                        string summary = showAsPermission ? CurrentWaitingConfirmSummary : BuildNeedsYouSummary();
                        string worktreeId = showAsPermission ? CurrentWaitingConfirmWorktreeId : "";
                        int toastCount = showAsPermission ? CurrentWaitingConfirmCount : _currentActiveNeedsYou.Count;
                        PinnedConfirmRequested?.Invoke(toastCount, summary, worktreeId, showAsPermission);
                    }

                    if (_currentActiveNeedsYou.Count > 0)
                    {
                        PinnedNeedsYouRequested?.Invoke(_currentActiveNeedsYou.Count, BuildNeedsYouSummary());
                    }
                }
                else if (!hasWaitingConfirm)
                {
                    ClearPinnedNeedsYouRequested?.Invoke();
                }

                if (_settings.StuckMinutes > 0 && snap.ActiveItems != null)
                {
                    for (int i = 0; i < snap.ActiveItems.Count; i++)
                    {
                        ActiveTaskItem it = snap.ActiveItems[i];
                        if (it.IsStuck(_settings.StuckMinutes) && !_alertedStuckIds.Contains(it.Id))
                        {
                            _alertedStuckIds.Add(it.Id);
                            triggerError = true;
                            ErrorShakeRequested?.Invoke();
                            TryEmitToast("stuck", it.WorkspaceName, it.ShortAgentLabel, "",
                                $"已 {_settings.StuckMinutes} 分钟无新动作，点此跳 Orca", it.WorktreeId, isBubbleVisible, isPetVisible);
                            break;
                        }
                    }
                }
            }
            else
            {
                _currentActiveNeedsYou.Clear();
                _currentPermissionSig = "";
                _dismissedPermissionSig = "";
                CurrentWaitingConfirmCount = 0;
                CurrentWaitingConfirmSummary = "";
                CurrentWaitingConfirmWorktreeId = "";
                AttentionVisualChanged?.Invoke(false, 0);
                ClearPinnedNeedsYouRequested?.Invoke();
            }

            _moodEngine.ApplySnapshot(
                snap.RunningCount,
                CurrentWaitingConfirmCount,
                snap.Connected,
                _isPetHovered,
                triggerCleanFinish,
                triggerError,
                utcNow);
            CrashLogger.RunningCount = snap.RunningCount;
        }

        private void RecomputeWaitingConfirm(PollSnapshot snap)
        {
            int permCount = Math.Max(0, snap?.Attention?.PermissionCount ?? 0);
            CurrentWaitingConfirmCount = permCount + _currentActiveNeedsYou.Count;

            if (permCount > 0)
            {
                string ws = !string.IsNullOrWhiteSpace(snap.Attention?.FirstPermissionWorkspace)
                    ? snap.Attention.FirstPermissionWorkspace.Trim()
                    : "Orca";
                string wt = (snap.Attention?.FirstPermissionWorktreeId ?? "").Trim();
                string nextPermSig = $"{permCount}|{wt}|{ws}";
                if (!string.Equals(nextPermSig, _currentPermissionSig, StringComparison.OrdinalIgnoreCase))
                {
                    // A new or changed permission request resets any prior toast dismissal.
                    _dismissedPermissionSig = "";
                }
                _currentPermissionSig = nextPermSig;
                CurrentWaitingConfirmSummary = permCount > 1 ? $"{ws} 等等待授权或确认" : $"{ws} 等待授权或确认";
                CurrentWaitingConfirmWorktreeId = wt;
            }
            else
            {
                _currentPermissionSig = "";
                _dismissedPermissionSig = "";
                if (_currentActiveNeedsYou.Count > 0)
                {
                    CurrentWaitingConfirmSummary = BuildNeedsYouSummary();
                    CurrentWaitingConfirmWorktreeId = "";
                }
                else
                {
                    CurrentWaitingConfirmSummary = "";
                    CurrentWaitingConfirmWorktreeId = "";
                }
            }
        }

        private string BuildNeedsYouSummary()
        {
            if (_currentActiveNeedsYou.Count == 0) return "";
            string summary = _currentActiveNeedsYou[0].Title ?? "";
            if (_currentActiveNeedsYou.Count > 1) summary += " 等";
            return summary;
        }

        private void TryEmitToast(string evType, string wsName, string agentLabel, string toolName, string detail, string worktreeId, bool isBubbleVisible, bool isPetVisible)
        {
            if (isBubbleVisible || !isPetVisible) return;

            string t = (evType ?? "started").Trim().ToLowerInvariant();
            if (t == "started" && !_settings.ShowStartToast) return;
            if (t == "progress" && !_settings.ShowProgressToast) return;
            if ((t == "finished" || t == "error") && !_settings.ShowFinishToast) return;

            if (IsInDnd())
            {
                if (t == "started") _missedDndStarted++;
                else if (t == "finished") _missedDndFinished++;
                else if (t == "error" || t == "permission" || t == "stuck") _missedDndErrors++;
                return;
            }

            string dedupeKey = $"{t}|{wsName ?? ""}|{toolName ?? ""}";
            double sinceLast = (DateTime.UtcNow - _lastToastShownUtc).TotalSeconds;
            int minGap = _settings.ToastCooldownSeconds > 0 ? _settings.ToastCooldownSeconds : 7;

            if (t == "progress")
            {
                if (sinceLast < minGap) return;
                if (dedupeKey == _lastToastDedupeKey && sinceLast < minGap * 2) return;
            }
            else if (t != "error" && t != "permission" && t != "stuck")
            {
                if (dedupeKey == _lastToastDedupeKey && sinceLast < minGap) return;
            }

            _lastToastShownUtc = DateTime.UtcNow;
            _lastToastDedupeKey = dedupeKey;

            ToastRequested?.Invoke(new ToastNotification
            {
                EventType = t,
                WorkspaceName = wsName,
                AgentLabel = agentLabel,
                ToolName = toolName,
                Detail = detail,
                WorktreeId = worktreeId
            });
        }

        private bool ShouldSuppressErrorAlert(PollSnapshot snap, StateEventInfo ev)
        {
            if (ev == null) return true;

            // If snapshot carries failedItems and all matching items for this workspace are already dismissed, suppress repeat alert.
            if (snap?.FailedItems != null && snap.FailedItems.Count > 0)
            {
                bool matchedAny = false;
                bool hasVisibleMatch = false;
                for (int i = 0; i < snap.FailedItems.Count; i++)
                {
                    FailedTaskItem f = snap.FailedItems[i];
                    if (f == null) continue;
                    bool sameWs = string.Equals(f.WorkspaceName ?? "", ev.WorkspaceName ?? "", StringComparison.OrdinalIgnoreCase);
                    bool closeTime = ev.At <= 0 || f.At <= 0 || Math.Abs(f.At - ev.At) <= 15000;
                    if (sameWs && closeTime)
                    {
                        matchedAny = true;
                        if (!_dismissedFailedIds.Contains(ResolveFailureKey(f)))
                        {
                            hasVisibleMatch = true;
                            break;
                        }
                    }
                }
                if (matchedAny && !hasVisibleMatch) return true;
            }

            string errKey = $"{(ev.WorkspaceName ?? "").Trim()}|{(ev.Title ?? "").Trim()}";
            DateTime nowUtc = DateTime.UtcNow;
            if (_recentErrorAlerts.TryGetValue(errKey, out DateTime prevUtc) && (nowUtc - prevUtc).TotalSeconds < 30)
                return true;

            _recentErrorAlerts[errKey] = nowUtc;
            if (_recentErrorAlerts.Count > 32)
            {
                var expired = new List<string>();
                foreach (var kv in _recentErrorAlerts)
                {
                    if ((nowUtc - kv.Value).TotalSeconds >= 60) expired.Add(kv.Key);
                }
                for (int i = 0; i < expired.Count; i++) _recentErrorAlerts.Remove(expired[i]);
            }
            return false;
        }
    }
}
