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

        private bool _hasInitialBaseline;
        private int _prevRunningCount;
        private string _lastHandledEventId;
        private DateTime _lastToastShownUtc = DateTime.MinValue;
        private string _lastToastDedupeKey = "";
        private readonly Dictionary<string, ActiveTaskItem> _previousActiveMap = new Dictionary<string, ActiveTaskItem>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _dismissedNeedsYou = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<NeedsYouItem> _currentActiveNeedsYou = new List<NeedsYouItem>();
        private readonly HashSet<string> _alertedStuckIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private int _missedDndStarted;
        private int _missedDndFinished;
        private int _missedDndErrors;

        public PollSnapshot LatestSnapshot { get; private set; }
        public IReadOnlyList<NeedsYouItem> CurrentActiveNeedsYou => _currentActiveNeedsYou;
        public bool HasMissedDndEvents => (_missedDndStarted + _missedDndFinished + _missedDndErrors) > 0;

        public event Action<ToastNotification> ToastRequested;
        public event Action<int, string> PinnedNeedsYouRequested;
        public event Action ClearPinnedNeedsYouRequested;
        public event Action<bool, int> AttentionVisualChanged;
        public event Action CelebrateRequested;
        public event Action ErrorShakeRequested;

        public PetController(AppSettings settings, SkinManager skinManager)
        {
            _settings = settings;
            _skinManager = skinManager;

            if (!string.IsNullOrWhiteSpace(settings.DismissedNeedsYou))
            {
                string[] parts = settings.DismissedNeedsYou.Split(',');
                for (int i = 0; i < parts.Length; i++)
                {
                    string id = parts[i].Trim();
                    if (!string.IsNullOrEmpty(id)) _dismissedNeedsYou.Add(id);
                }
            }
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

        public void DismissCurrentNeedsYou()
        {
            for (int i = 0; i < _currentActiveNeedsYou.Count; i++)
            {
                if (!string.IsNullOrEmpty(_currentActiveNeedsYou[i].Id))
                    _dismissedNeedsYou.Add(_currentActiveNeedsYou[i].Id);
            }
            _currentActiveNeedsYou.Clear();
            _settings.DismissedNeedsYou = string.Join(",", _dismissedNeedsYou);
            int unreadCount = LatestSnapshot?.Attention?.UnreadCount ?? 0;
            AttentionVisualChanged?.Invoke(false, unreadCount);
        }

        public void ProcessSnapshot(PollSnapshot snap, bool isBubbleVisible, bool isPetVisible)
        {
            if (snap == null) return;
            LatestSnapshot = snap;

            if (_hasInitialBaseline && snap.Connected)
            {
                bool toastShown = false;

                if (snap.FromPlugin && snap.LastEvent != null && !string.IsNullOrEmpty(snap.LastEvent.Id)
                    && snap.LastEvent.Id != _lastHandledEventId)
                {
                    _lastHandledEventId = snap.LastEvent.Id;
                    string evType = (snap.LastEvent.Type ?? "").ToLowerInvariant();
                    if (evType == "error") ErrorShakeRequested?.Invoke();

                    string targetWt = snap.Attention?.FirstPermissionWorktreeId;
                    TryEmitToast(snap.LastEvent.Type, snap.LastEvent.WorkspaceName, snap.LastEvent.ShortAgentLabel,
                        snap.LastEvent.ToolName, snap.LastEvent.Title, targetWt, isBubbleVisible, isPetVisible);
                    toastShown = true;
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
                    CelebrateRequested?.Invoke();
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

                int unreadCount = snap.Attention?.UnreadCount ?? 0;
                bool hasNeedsYou = _currentActiveNeedsYou.Count > 0;
                AttentionVisualChanged?.Invoke(hasNeedsYou, unreadCount);

                if (hasNeedsYou && !isBubbleVisible && !IsInDnd())
                {
                    string summary = _currentActiveNeedsYou[0].Title;
                    if (_currentActiveNeedsYou.Count > 1) summary += " 等";
                    PinnedNeedsYouRequested?.Invoke(_currentActiveNeedsYou.Count, summary);
                }
                else if (!hasNeedsYou)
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
                            ErrorShakeRequested?.Invoke();
                            TryEmitToast("stuck", it.WorkspaceName, it.ShortAgentLabel, "",
                                $"已 {_settings.StuckMinutes} 分钟无新动作，点此跳 Orca", it.WorktreeId, isBubbleVisible, isPetVisible);
                            break;
                        }
                    }
                }
            }

            CrashLogger.RunningCount = snap.RunningCount;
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
    }
}
