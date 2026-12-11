using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace OrcaPet.Core
{
    public class OrcaPoller
    {
        private readonly string _orcaExePath;
        private int _isPolling;

        public OrcaPoller()
        {
            _orcaExePath = PlatformInterop.ResolveOrcaExecutable();
        }

        public void PollAsync(Action<PollSnapshot> onCompleted)
        {
            if (Interlocked.CompareExchange(ref _isPolling, 1, 0) != 0)
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                PollSnapshot snapshot;
                try
                {
                    snapshot = PollSync();
                }
                catch (Exception ex)
                {
                    snapshot = new PollSnapshot
                    {
                        Connected = false,
                        ErrorMessage = "轮询异常: " + ex.Message,
                        PolledAt = DateTime.Now
                    };
                }
                finally
                {
                    Interlocked.Exchange(ref _isPolling, 0);
                }

                onCompleted?.Invoke(snapshot);
            });
        }

        public PollSnapshot PollSync()
        {
            var snapshot = new PollSnapshot { PolledAt = DateTime.Now };
            string errWorktree = null;
            string worktreeJson = null;
            string errAgent = null;
            string agentJson = null;

            using (var doneAgent = new ManualResetEvent(false))
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try { agentJson = RunOrcaCommand("agent list --json", 6000, out errAgent); }
                    finally { doneAgent.Set(); }
                });

                worktreeJson = RunOrcaCommand("worktree ps --json", 6000, out errWorktree);
                doneAgent.WaitOne(7000);
            }

            if (string.IsNullOrWhiteSpace(worktreeJson) && string.IsNullOrWhiteSpace(agentJson))
            {
                snapshot.Connected = false;
                snapshot.ErrorMessage = !string.IsNullOrWhiteSpace(errWorktree)
                    ? errWorktree
                    : (!string.IsNullOrWhiteSpace(errAgent) ? errAgent : "未检测到 Orca 响应");
                return snapshot;
            }

            var merged = new Dictionary<string, ActiveTaskItem>(StringComparer.OrdinalIgnoreCase);
            bool anyOk = false;

            if (!string.IsNullOrWhiteSpace(worktreeJson) && ParseWorktreePs(worktreeJson, merged, out int totalWt))
            {
                anyOk = true;
                snapshot.TotalWorktrees = totalWt;
            }

            if (!string.IsNullOrWhiteSpace(agentJson) && ParseAgentList(agentJson, merged))
            {
                anyOk = true;
            }

            snapshot.Connected = anyOk;
            if (!anyOk)
            {
                snapshot.ErrorMessage = "Orca 返回数据格式异常";
                return snapshot;
            }

            var list = new List<ActiveTaskItem>(merged.Values);
            list.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));
            snapshot.ActiveItems = list;
            return snapshot;
        }

        private string RunOrcaCommand(string arguments, int timeoutMs, out string error)
        {
            error = null;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _orcaExePath,
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };

                using var proc = new Process { StartInfo = psi };
                var stdout = new StringBuilder();
                var stderr = new StringBuilder();

                proc.OutputDataReceived += (s, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) stderr.AppendLine(e.Data); };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                if (!proc.WaitForExit(timeoutMs))
                {
                    try { proc.Kill(); } catch { }
                    error = "Orca CLI 响应超时";
                    return null;
                }

                proc.WaitForExit();
                string output = stdout.ToString().Trim();
                if (proc.ExitCode != 0 && string.IsNullOrEmpty(output))
                {
                    string errText = stderr.ToString().Trim();
                    error = string.IsNullOrEmpty(errText) ? "Orca 未运行" : FirstLine(errText);
                    return null;
                }
                return output;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private static bool ParseWorktreePs(string json, Dictionary<string, ActiveTaskItem> merged, out int totalWorktrees)
        {
            totalWorktrees = 0;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!GetBool(root, "ok") || !root.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.Object)
                    return false;

                if (!result.TryGetProperty("worktrees", out JsonElement worktrees) || worktrees.ValueKind != JsonValueKind.Array)
                    return true;

                int wtCount = 0;
                foreach (JsonElement wt in worktrees.EnumerateArray())
                {
                    wtCount++;
                    if (wt.ValueKind != JsonValueKind.Object) continue;

                    string wtId = GetStr(wt, "worktreeId");
                    string botName = GetStr(wt, "bot") ?? "";
                    string wsName = FirstNonEmpty(GetStr(wt, "displayName"), botName, GetStr(wt, "repo"), "未命名工作区");
                    string wtStatus = GetStr(wt, "status");
                    long wtUpdatedAt = GetLong(wt, "lastActivityAt");

                    bool hasActiveAgent = false;
                    if (wt.TryGetProperty("agents", out JsonElement agents) && agents.ValueKind == JsonValueKind.Array)
                    {
                        int j = 0;
                        foreach (JsonElement ag in agents.EnumerateArray())
                        {
                            j++;
                            if (ag.ValueKind != JsonValueKind.Object) continue;
                            string state = GetStr(ag, "state");
                            if (!IsActiveState(state)) continue;

                            hasActiveAgent = true;
                            string sessionId = FirstNonEmpty(GetStr(ag, "orcaSessionId"), GetStr(ag, "paneKey"), wtId + ":agent:" + j);
                            string title = FirstNonEmpty(GetStr(ag, "taskTitle"), GetStr(ag, "displayName"), GetStr(ag, "conversationName"), GetStr(ag, "prompt"));
                            string agentType = FirstNonEmpty(GetStr(ag, "agentType"), GetStr(ag, "agent"), "agent");
                            string toolName = GetStr(ag, "toolName");
                            string toolInput = CleanTitle(GetStr(ag, "toolInput"));
                            string lastAction = "";
                            if (!string.IsNullOrWhiteSpace(toolName))
                            {
                                string shortArg = toolInput.Length > 36 ? toolInput.Substring(0, 35) + "…" : toolInput;
                                lastAction = !string.IsNullOrWhiteSpace(shortArg) ? $"{toolName} · {shortArg}" : toolName;
                            }
                            else
                            {
                                string lastMsg = CleanTitle(GetStr(ag, "lastAssistantMessage"));
                                if (!string.IsNullOrWhiteSpace(lastMsg))
                                    lastAction = lastMsg.Length > 40 ? lastMsg.Substring(0, 39) + "…" : lastMsg;
                            }
                            long startedAt = GetLong(ag, "stateStartedAt");
                            long updatedAt = GetLong(ag, "updatedAt");
                            if (updatedAt <= 0) updatedAt = wtUpdatedAt;
                            if (startedAt <= 0) startedAt = updatedAt;

                            var item = new ActiveTaskItem
                            {
                                Id = sessionId,
                                WorkspaceName = wsName,
                                BotName = botName,
                                AgentType = agentType,
                                State = state,
                                Title = CleanTitle(title),
                                ToolName = toolName,
                                LastAction = lastAction,
                                WorktreeId = wtId,
                                StartedAt = startedAt,
                                UpdatedAt = updatedAt
                            };
                            if (!string.IsNullOrWhiteSpace(lastAction))
                                item.RecentActions.Add(lastAction);
                            merged[sessionId] = item;
                        }
                    }

                    if (!hasActiveAgent && IsActiveState(wtStatus))
                    {
                        string key = "wt:" + wtId;
                        if (!merged.ContainsKey(key))
                        {
                            merged[key] = new ActiveTaskItem
                            {
                                Id = key,
                                WorkspaceName = wsName,
                                BotName = botName,
                                AgentType = "terminal",
                                State = wtStatus,
                                Title = "工作区任务运行中",
                                WorktreeId = wtId,
                                StartedAt = wtUpdatedAt,
                                UpdatedAt = wtUpdatedAt
                            };
                        }
                    }
                }
                totalWorktrees = wtCount;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool ParseAgentList(string json, Dictionary<string, ActiveTaskItem> merged)
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!GetBool(root, "ok") || !root.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.Object)
                    return false;

                if (!result.TryGetProperty("agents", out JsonElement agents) || agents.ValueKind != JsonValueKind.Array)
                    return true;

                int i = 0;
                foreach (JsonElement ag in agents.EnumerateArray())
                {
                    i++;
                    if (ag.ValueKind != JsonValueKind.Object) continue;
                    string state = GetStr(ag, "state");
                    if (!IsActiveState(state)) continue;

                    string sessionId = FirstNonEmpty(GetStr(ag, "orcaSessionId"), GetStr(ag, "paneKey"), "agent-list:" + i);
                    string wsName = FirstNonEmpty(GetStr(ag, "workspace"), GetStr(ag, "repo"), "Orca Agent");
                    string agentType = FirstNonEmpty(GetStr(ag, "agent"), "agent");
                    string title = CleanTitle(GetStr(ag, "title"));
                    string wtId = GetStr(ag, "worktreeId");
                    long updatedAt = GetLong(ag, "updatedAt");

                    if (merged.TryGetValue(sessionId, out ActiveTaskItem existing))
                    {
                        if (string.IsNullOrWhiteSpace(existing.Title) && !string.IsNullOrWhiteSpace(title))
                            existing.Title = title;
                        if (string.IsNullOrWhiteSpace(existing.WorkspaceName))
                            existing.WorkspaceName = wsName;
                        if (updatedAt > existing.UpdatedAt)
                            existing.UpdatedAt = updatedAt;
                    }
                    else
                    {
                        merged[sessionId] = new ActiveTaskItem
                        {
                            Id = sessionId,
                            WorkspaceName = wsName,
                            AgentType = agentType,
                            State = state,
                            Title = title,
                            WorktreeId = wtId,
                            UpdatedAt = updatedAt
                        };
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsActiveState(string state)
        {
            if (string.IsNullOrWhiteSpace(state)) return false;
            string s = state.Trim().ToLowerInvariant();
            return s == "working" || s == "running" || s == "thinking" || s == "busy"
                || s == "starting" || s == "streaming" || s == "tool_use" || s == "in_progress";
        }

        private static string CleanTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Replace("\r", " ").Replace("\n", " ").Trim();
            while (s.Contains("  ")) s = s.Replace("  ", " ");
            return s.Length > 72 ? s.Substring(0, 71) + "…" : s;
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int idx = text.IndexOfAny(new[] { '\r', '\n' });
            return idx > 0 ? text.Substring(0, idx) : text;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            for (int i = 0; i < values.Length; i++)
                if (!string.IsNullOrWhiteSpace(values[i])) return values[i].Trim();
            return "";
        }

        private static string GetStr(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind != JsonValueKind.Null && el.ValueKind != JsonValueKind.Undefined)
                return el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : el.ToString();
            return "";
        }

        private static bool GetBool(JsonElement obj, string key) =>
            obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.True;

        private static long GetLong(JsonElement obj, string key)
        {
            if (obj.TryGetProperty(key, out JsonElement el) && el.ValueKind == JsonValueKind.Number)
            {
                if (el.TryGetInt64(out long v)) return v;
                if (el.TryGetDouble(out double d)) return (long)d;
            }
            return 0;
        }
    }
}
