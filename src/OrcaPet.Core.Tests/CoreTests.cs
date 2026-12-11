using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using OrcaPet.Core;
using Xunit;

namespace OrcaPet.Core.Tests
{
    public class CoreTests
    {
        [Fact]
        public void PetController_DiffsStartedProgressFinishedAndCelebrate()
        {
            var settings = new AppSettings { ToastCooldownSeconds = 1, ManualDnd = false, AutoDndFullscreen = false };
            var skins = new SkinManager(Path.Combine(Path.GetTempPath(), "orca-pet-noskins-" + Guid.NewGuid().ToString("N")));
            var ctrl = new PetController(settings, skins);

            var toasts = new List<ToastNotification>();
            int celebrateCount = 0;
            ctrl.ToastRequested += n => toasts.Add(n);
            ctrl.CelebrateRequested += () => celebrateCount++;

            // Baseline (empty connected)
            ctrl.ProcessSnapshot(new PollSnapshot { Connected = true }, false, true);
            Assert.Empty(toasts);

            // 1. Newly started task
            var task1 = new ActiveTaskItem { Id = "t1", WorkspaceName = "demo", AgentType = "antigravity", ToolName = "read_file", Title = "Check code" };
            ctrl.ProcessSnapshot(new PollSnapshot { Connected = true, ActiveItems = new List<ActiveTaskItem> { task1 } }, false, true);
            Assert.Single(toasts);
            Assert.Equal("started", toasts[0].EventType);

            // 2. All finished cleanly -> finished toast + celebrate
            ctrl.ProcessSnapshot(new PollSnapshot { Connected = true, ActiveItems = new List<ActiveTaskItem>() }, false, true);
            Assert.Equal(2, toasts.Count);
            Assert.Equal("finished", toasts[1].EventType);
            Assert.Equal(1, celebrateCount);
        }

        [Fact]
        public void PetController_QueuesEventsDuringDndAndFlushesSummary()
        {
            var settings = new AppSettings { ManualDnd = true, AutoDndFullscreen = false };
            var skins = new SkinManager(Path.Combine(Path.GetTempPath(), "orca-pet-noskins-" + Guid.NewGuid().ToString("N")));
            var ctrl = new PetController(settings, skins);

            var toasts = new List<ToastNotification>();
            ctrl.ToastRequested += n => toasts.Add(n);

            // Baseline
            ctrl.ProcessSnapshot(new PollSnapshot { Connected = true }, false, true);

            // Start & finish during Manual DND
            ctrl.ProcessSnapshot(new PollSnapshot
            {
                Connected = true,
                ActiveItems = new List<ActiveTaskItem> { new ActiveTaskItem { Id = "t1", WorkspaceName = "ws", AgentType = "claude" } }
            }, false, true);
            ctrl.ProcessSnapshot(new PollSnapshot { Connected = true, ActiveItems = new List<ActiveTaskItem>() }, false, true);

            Assert.Empty(toasts);
            Assert.True(ctrl.HasMissedDndEvents);

            // Exit DND and flush summary
            settings.ManualDnd = false;
            ctrl.FlushDndSummaryIfReady(false, true);
            Assert.Single(toasts);
            Assert.Equal("summary", toasts[0].EventType);
            Assert.Contains("新开始 1", toasts[0].Detail);
            Assert.Contains("完成 1", toasts[0].Detail);
            Assert.False(ctrl.HasMissedDndEvents);
        }

        [Fact]
        public void StateFileWatcher_ParsesLocalRemoteMergedItemsAndRemoteOffline()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "orca-pet-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            string stateFile = Path.Combine(tmpDir, "state.json");
            try
            {
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                string json = @"{
                    ""updatedAt"": " + nowMs + @",
                    ""totalWorktrees"": 5,
                    ""activeItems"": [
                        { ""id"": ""local-1"", ""workspaceName"": ""orca-pet"", ""agentType"": ""antigravity"", ""hasUnread"": true, ""recentActions"": [""edit App.cs"", ""run build""] },
                        { ""id"": ""remote:node2:term-9"", ""workspaceName"": ""gateway"", ""hostId"": ""node2"", ""hostLabel"": ""node2"", ""agentType"": ""claude"", ""hasUnread"": false }
                    ],
                    ""remoteOffline"": [""node3""],
                    ""attention"": { ""unreadCount"": 1, ""needsYou"": [{ ""id"": ""item:7:v1"", ""number"": 7, ""title"": ""Review PR"", ""status"": ""needs_you"" }] }
                }";
                File.WriteAllText(stateFile, json, Encoding.UTF8);

                using var watcher = new StateFileWatcher(stateFile);
                PollSnapshot snap = watcher.TryReadSnapshot();
                Assert.NotNull(snap);
                Assert.True(snap.Connected);
                Assert.Equal(2, snap.RunningCount);
                Assert.Equal("node2", snap.ActiveItems[1].HostLabel);
                Assert.Single(snap.RemoteOffline);
                Assert.Equal("node3", snap.RemoteOffline[0]);
                Assert.Equal(1, snap.Attention.UnreadCount);
                Assert.Single(snap.Attention.NeedsYou);
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        [Fact]
        public void SettingsStore_RoundTripsAllFieldsAndSanitizesNewlines()
        {
            string tmpFile = Path.Combine(Path.GetTempPath(), "orca-pet-cfg-" + Guid.NewGuid().ToString("N") + ".cfg");
            try
            {
                var src = new AppSettings
                {
                    Left = 1234.5,
                    Top = 678.25,
                    HasSavedPosition = true,
                    SkinId = "mikan",
                    CountStyle = "C",
                    PanelTheme = "light",
                    PrivacyMode = true,
                    AutoDndFullscreen = false,
                    ManualDnd = true,
                    StuckMinutes = 15,
                    AutoStart = false,
                    AutoSwitch = false,
                    MiniMode = true,
                    MinDwellSeconds = 12,
                    FallbackPollSeconds = 90,
                    ShowStartToast = false,
                    ShowProgressToast = true,
                    ShowFinishToast = false,
                    ToastCooldownSeconds = 11,
                    StateFilePath = "C:\\temp\\state.json\r\nInjected=1",
                    DismissedNeedsYou = "item:1:v1,item:2:v1"
                };

                SettingsStore.Save(src, tmpFile);
                AppSettings loaded = SettingsStore.Load(tmpFile);

                Assert.True(loaded.HasSavedPosition);
                Assert.Equal(1234.5, loaded.Left);
                Assert.Equal(678.25, loaded.Top);
                Assert.Equal("mikan", loaded.SkinId);
                Assert.Equal("C", loaded.CountStyle);
                Assert.Equal("light", loaded.PanelTheme);
                Assert.True(loaded.PrivacyMode);
                Assert.False(loaded.AutoDndFullscreen);
                Assert.True(loaded.ManualDnd);
                Assert.Equal(15, loaded.StuckMinutes);
                Assert.False(loaded.AutoStart);
                Assert.False(loaded.AutoSwitch);
                Assert.True(loaded.MiniMode);
                Assert.Equal(12, loaded.MinDwellSeconds);
                Assert.Equal(90, loaded.FallbackPollSeconds);
                Assert.DoesNotContain("\n", loaded.StateFilePath);
            }
            finally
            {
                try { File.Delete(tmpFile); } catch { }
            }
        }

        [Fact]
        public void SkinManager_EnforcesFolderContainmentAndPngOnly()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "orca-pet-skins-" + Guid.NewGuid().ToString("N"));
            string skinDir = Path.Combine(tmpRoot, "custom-1");
            Directory.CreateDirectory(skinDir);
            try
            {
                File.WriteAllBytes(Path.Combine(tmpRoot, "escape.png"), new byte[] { 137, 80, 78, 71 });
                File.WriteAllBytes(Path.Combine(skinDir, "ok.png"), new byte[] { 137, 80, 78, 71 });
                File.WriteAllText(Path.Combine(skinDir, "bad.txt"), "not a png");
                File.WriteAllText(Path.Combine(skinDir, "skin.json"), @"{
                    ""displayName"": ""Custom"",
                    ""frames"": { ""idle"": [""ok.png"", ""../escape.png"", ""bad.txt""] }
                }");

                var mgr = new SkinManager(tmpRoot);
                SkinDefinition def = mgr.GetById("custom-1");
                Assert.NotNull(def);
                ResolvedSkinFramePaths resolved = mgr.ResolveFramePaths(def);
                Assert.Single(resolved.Idle);
                Assert.EndsWith("ok.png", resolved.Idle[0], StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        [Fact]
        public void SkinManager_AppliesLocalOverridesOverRepoSkinJson()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "orca-pet-ovr-" + Guid.NewGuid().ToString("N"));
            string mikanDir = Path.Combine(tmpRoot, "mikan");
            Directory.CreateDirectory(mikanDir);
            try
            {
                File.WriteAllText(Path.Combine(mikanDir, "skin.json"), @"{
                    ""displayName"": ""小橘猫 Mikan"",
                    ""builtin"": ""cat"",
                    ""for"": [""workspace:repo-default""]
                }", Encoding.UTF8);

                File.WriteAllText(Path.Combine(tmpRoot, "local.overrides.json"), @"{
                    ""mikan"": [""bot:custom-bot"", ""workspace:local-ws""]
                }", Encoding.UTF8);

                var mgr = new SkinManager(tmpRoot);
                SkinDefinition mikan = mgr.GetById("mikan");
                Assert.NotNull(mikan);
                Assert.Equal(2, mikan.ForTargets.Count);
                Assert.Contains("bot:custom-bot", mikan.ForTargets);
                Assert.DoesNotContain("workspace:repo-default", mikan.ForTargets);

                // Verify ResolveDesiredSkin honors overridden mapping
                var snap = new PollSnapshot
                {
                    Connected = true,
                    ActiveItems = new List<ActiveTaskItem>
                    {
                        new ActiveTaskItem { Id = "1", WorkspaceName = "local-ws", BotName = "other", StartedAt = 100 }
                    }
                };
                SkinDefinition resolved = mgr.ResolveDesiredSkin(snap, new AppSettings { SkinId = "orca", AutoSwitch = true });
                Assert.Equal("mikan", resolved.Id);
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        [Fact]
        public void SkinManager_SkipsInvalidOverrideTypesAndKeepsDefault()
        {
            string tmpRoot = Path.Combine(Path.GetTempPath(), "orca-pet-ovr-bad-" + Guid.NewGuid().ToString("N"));
            string orcaDir = Path.Combine(tmpRoot, "orca");
            Directory.CreateDirectory(orcaDir);
            try
            {
                File.WriteAllText(Path.Combine(orcaDir, "skin.json"), @"{
                    ""displayName"": ""小虎鲸 Orca"",
                    ""builtin"": ""orca"",
                    ""for"": [""workspace:keep-me""]
                }", Encoding.UTF8);

                File.WriteAllText(Path.Combine(tmpRoot, "local.overrides.json"), @"{
                    ""orca"": 12345
                }", Encoding.UTF8);

                var mgr = new SkinManager(tmpRoot);
                SkinDefinition orca = mgr.GetById("orca");
                Assert.NotNull(orca);
                Assert.Single(orca.ForTargets);
                Assert.Equal("workspace:keep-me", orca.ForTargets[0]);
            }
            finally
            {
                try { Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        [Fact]
        public void RuntimeLogger_RedactsUserAndProjectPaths()
        {
            string raw = @"Error at C:\Users\alice\AppData\foo and C:\dev\workspace\orca-pet-avalonia\src\Program.cs:42";
            string redacted = RuntimeLogger.RedactSensitive(raw);
            Assert.Contains(@"C:\Users\<user>\AppData\foo", redacted);
            Assert.Contains(@"<orca-pet>\src\Program.cs:42", redacted);
            Assert.DoesNotContain("alice", redacted);
        }
    }
}
