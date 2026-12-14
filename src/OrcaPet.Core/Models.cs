using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace OrcaPet.Core
{
    public static class TextCleaner
    {
        private static readonly Regex CodeBlockRx = new Regex(@"```[\s\S]*?```", RegexOptions.Compiled);
        private static readonly Regex InlineCodeRx = new Regex(@"`([^`]+)`", RegexOptions.Compiled);
        private static readonly Regex LinkRx = new Regex(@"!?\[([^\]]*)\]\([^)]+\)", RegexOptions.Compiled);
        private static readonly Regex BoldRx = new Regex(@"(\*\*|__)([^*_]+)\1", RegexOptions.Compiled);
        private static readonly Regex PrefixRx = new Regex(@"^\s*(?:#{1,6}\s+|>\s?|[-*+]\s+|\d+\.\s+)", RegexOptions.Compiled | RegexOptions.Multiline);
        private static readonly Regex LeftoverMdRx = new Regex(@"[*`#>]+", RegexOptions.Compiled);
        private static readonly Regex MultiSpaceRx = new Regex(@"\s{2,}", RegexOptions.Compiled);

        public static string Clean(string raw, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = CodeBlockRx.Replace(raw, " ");
            s = InlineCodeRx.Replace(s, "$1");
            s = LinkRx.Replace(s, "$1");
            s = BoldRx.Replace(s, "$2");
            s = PrefixRx.Replace(s, "");
            s = LeftoverMdRx.Replace(s, " ");
            s = s.Replace("\r", " ").Replace("\n", " ");
            s = MultiSpaceRx.Replace(s, " ").Trim();
            if (maxLen > 1 && s.Length > maxLen)
                s = s.Substring(0, maxLen - 1) + "…";
            return s;
        }
    }

    public enum BuiltinSkinKind
    {
        Orca = 0,
        Cat = 1,
        Wisp = 2
    }

    public class SkinDefinition
    {
        public string Id { get; set; }
        public string DisplayName { get; set; }
        public string FolderPath { get; set; }
        public List<string> ForTargets { get; set; }
        public int Fps { get; set; }
        public int Size { get; set; }
        public BuiltinSkinKind FallbackBuiltin { get; set; }

        public List<string> IdleFrames { get; set; }
        public List<string> BusyFrames { get; set; }
        public List<string> SleepFrames { get; set; }
        public List<string> BlinkFrames { get; set; }
        public List<string> WaitingFrames { get; set; }
        public List<string> DoneFrames { get; set; }
        public List<string> ErrorFrames { get; set; }

        public bool HasExternalFrames =>
            (IdleFrames != null && IdleFrames.Count > 0)
            || (BusyFrames != null && BusyFrames.Count > 0)
            || (SleepFrames != null && SleepFrames.Count > 0)
            || (WaitingFrames != null && WaitingFrames.Count > 0)
            || (DoneFrames != null && DoneFrames.Count > 0)
            || (ErrorFrames != null && ErrorFrames.Count > 0);

        public SkinDefinition()
        {
            ForTargets = new List<string>();
            IdleFrames = new List<string>();
            BusyFrames = new List<string>();
            SleepFrames = new List<string>();
            BlinkFrames = new List<string>();
            WaitingFrames = new List<string>();
            DoneFrames = new List<string>();
            ErrorFrames = new List<string>();
            Fps = 6;
            Size = 96;
            FallbackBuiltin = BuiltinSkinKind.Orca;
        }
    }

    public class ResolvedSkinFramePaths
    {
        public int DecodePixelWidth { get; set; } = 96;
        public List<string> Idle { get; } = new List<string>();
        public List<string> Busy { get; } = new List<string>();
        public List<string> Sleep { get; } = new List<string>();
        public List<string> Blink { get; } = new List<string>();
        public List<string> Waiting { get; } = new List<string>();
        public List<string> Done { get; } = new List<string>();
        public List<string> Error { get; } = new List<string>();

        public bool HasAnyValidFrame =>
            Idle.Count > 0 || Busy.Count > 0 || Sleep.Count > 0
            || Waiting.Count > 0 || Done.Count > 0 || Error.Count > 0;
    }

    public class ActiveTaskItem
    {
        public string Id { get; set; }
        public string WorkspaceName { get; set; }
        public string BotName { get; set; }
        public string HostId { get; set; }
        public string HostLabel { get; set; }
        public bool HasUnread { get; set; }
        public string AgentType { get; set; }
        public string State { get; set; }
        public string Title { get; set; }
        public string ToolName { get; set; }
        public string LastAction { get; set; }
        public List<string> RecentActions { get; set; }
        public string WorktreeId { get; set; }
        public long StartedAt { get; set; }
        public long UpdatedAt { get; set; }
        public long LastActivityAt { get; set; }

        public ActiveTaskItem()
        {
            RecentActions = new List<string>();
        }

        public bool IsStuck(int stuckMinutes)
        {
            if (stuckMinutes <= 0) return false;
            long refMs = LastActivityAt > 0 ? LastActivityAt : (UpdatedAt > 0 ? UpdatedAt : StartedAt);
            if (refMs <= 0) return false;
            DateTime utc = DateTimeOffset.FromUnixTimeMilliseconds(refMs).UtcDateTime;
            return (DateTime.UtcNow - utc).TotalMinutes >= stuckMinutes;
        }

        public long RecencyKey => StartedAt > 0 ? StartedAt : UpdatedAt;

        public string ElapsedLabel
        {
            get
            {
                long startMs = StartedAt > 0 ? StartedAt : UpdatedAt;
                if (startMs <= 0) return "";
                DateTime startUtc = DateTimeOffset.FromUnixTimeMilliseconds(startMs).UtcDateTime;
                TimeSpan diff = DateTime.UtcNow - startUtc;
                if (diff.TotalSeconds < 0) return "刚启动";
                if (diff.TotalMinutes < 1) return $"已 {Math.Max(1, (int)diff.TotalSeconds)} 秒";
                if (diff.TotalHours < 1) return $"已 {(int)diff.TotalMinutes} 分钟";
                return $"已 {(int)diff.TotalHours}h {diff.Minutes}m";
            }
        }

        public string DisplaySubtitle
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(LastAction))
                    return TextCleaner.Clean(LastAction, 56);

                string subtitle = TextCleaner.Clean(Title, 56);
                if (!string.IsNullOrWhiteSpace(ToolName))
                {
                    if (string.IsNullOrEmpty(subtitle))
                        return "正在执行：" + ToolName;
                    return $"{ToolName} · {subtitle}";
                }
                if (!string.IsNullOrEmpty(subtitle))
                    return subtitle;

                string elapsed = ElapsedLabel;
                return string.IsNullOrEmpty(elapsed) ? "工作中…" : ("工作中 · " + elapsed);
            }
        }

        public string ShortAgentLabel
        {
            get
            {
                if (string.IsNullOrWhiteSpace(AgentType)) return "agent";
                string lower = AgentType.Trim().ToLowerInvariant();
                if (lower == "antigravity") return "agy";
                if (lower == "claude") return "claude";
                if (lower == "codex") return "codex";
                return lower;
            }
        }
    }

    public class StateEventInfo
    {
        public string Id { get; set; }
        public string Type { get; set; }
        public string WorkspaceName { get; set; }
        public string AgentType { get; set; }
        public string ToolName { get; set; }
        public string Title { get; set; }
        public long At { get; set; }

        public string ShortAgentLabel
        {
            get
            {
                if (string.IsNullOrWhiteSpace(AgentType)) return "agent";
                string lower = AgentType.Trim().ToLowerInvariant();
                if (lower == "antigravity") return "agy";
                return lower;
            }
        }
    }

    public class NeedsYouItem
    {
        public string Id { get; set; }
        public int Number { get; set; }
        public string Title { get; set; }
        public string Status { get; set; }
    }

    public class AttentionInfo
    {
        public List<NeedsYouItem> NeedsYou { get; set; }
        public int UnreadCount { get; set; }
        public int PermissionCount { get; set; }
        public string FirstPermissionWorktreeId { get; set; }
        public string FirstPermissionWorkspace { get; set; }

        public AttentionInfo()
        {
            NeedsYou = new List<NeedsYouItem>();
        }
    }

    public class FailedTaskItem
    {
        public string Id { get; set; }
        public string WorkspaceName { get; set; }
        public string AgentType { get; set; }
        public string WorktreeId { get; set; }
        public string ErrorSummary { get; set; }
        public string HostLabel { get; set; }
        public long At { get; set; }
    }

    public class DailyReportInfo
    {
        public string Date { get; set; }
        public int StartedCount { get; set; }
        public int CompletedCount { get; set; }
        public int FailedCount { get; set; }
        public long TotalDurationMs { get; set; }
    }

    public class PollSnapshot
    {
        public bool Connected { get; set; }
        public bool FromPlugin { get; set; }
        public string ErrorMessage { get; set; }
        public DateTime PolledAt { get; set; }
        public List<ActiveTaskItem> ActiveItems { get; set; }
        public List<FailedTaskItem> FailedItems { get; set; }
        public List<string> RemoteOffline { get; set; }
        public int TotalWorktrees { get; set; }
        public StateEventInfo LastEvent { get; set; }
        public AttentionInfo Attention { get; set; }
        public DailyReportInfo DailyReport { get; set; }

        public int RunningCount => ActiveItems != null ? ActiveItems.Count : 0;

        public PollSnapshot()
        {
            ActiveItems = new List<ActiveTaskItem>();
            FailedItems = new List<FailedTaskItem>();
            RemoteOffline = new List<string>();
            Attention = new AttentionInfo();
            DailyReport = new DailyReportInfo();
            PolledAt = DateTime.Now;
        }
    }

    public class AppSettings
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public bool HasSavedPosition { get; set; }
        public string SkinId { get; set; } = "orca";
        public string CountStyle { get; set; } = "A";
        public string PanelTheme { get; set; } = "orca";
        public bool PrivacyMode { get; set; }
        public bool AutoDndFullscreen { get; set; } = true;
        public bool ManualDnd { get; set; }
        public int StuckMinutes { get; set; } = 10;
        public bool AutoStart { get; set; } = true;
        public bool AutoSwitch { get; set; } = true;
        public int MinDwellSeconds { get; set; } = 9;
        public int FallbackPollSeconds { get; set; } = 60;
        public bool MiniMode { get; set; }
        public bool ShowStartToast { get; set; } = true;
        public bool ShowProgressToast { get; set; } = true;
        public bool ShowFinishToast { get; set; } = true;
        public int ToastCooldownSeconds { get; set; } = 7;
        public string StateFilePath { get; set; } = "";
        public string DismissedNeedsYou { get; set; } = "";
        public bool PendingResetPosition { get; set; }
        public bool PendingReloadSkins { get; set; }
    }
}
