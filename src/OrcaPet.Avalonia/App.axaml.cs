using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using OrcaPet.Core;

namespace OrcaPet.Avalonia
{
    public partial class App : Application
    {
        public static bool EnableMemLog { get; set; }
        public static bool IsSoftwareRender { get; set; } = true;

        private AppSettings _settings;
        private SkinManager _skinManager;
        private OrcaPoller _poller;
        private StateFileWatcher _stateWatcher;
        private PetController _controller;
        private PetWindow _petWindow;
        private BubbleWindow _bubbleWindow;
        private ToastWindow _toastWindow;
        private TrayIconHelper _tray;

        private FileSystemWatcher _cfgWatcher;
        private Timer _cfgDebounce;
        private DateTime _lastSelfSaveUtc = DateTime.MinValue;
        private DateTime _lastSelfDismissUtc = DateTime.MinValue;

        private DispatcherTimer _hideBubbleTimer;
        private DispatcherTimer _dndResumeTimer;
        private DispatcherTimer _dwellTimer;
        private DispatcherTimer _fallbackTimer;
        private DispatcherTimer _memLogTimer;
        private DispatcherTimer _dismissReloadRetryTimer;

        private bool _isPetHovered;
        private bool _isBubbleHovered;
        private bool _isBubblePinnedByClick;
        private DateTime _lastAutoSwitchUtc = DateTime.MinValue;
        private SkinDefinition _pendingAutoSkin;

        public override void Initialize()
        {
            AvaloniaXamlLoader.Load(this);
        }

        public override void OnFrameworkInitializationCompleted()
        {
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                e.Handled = true;
                CrashLogger.HandleFatal(e.Exception, 1, false);
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                e.SetObserved();
                RuntimeLogger.Error("UnobservedTaskException", e.Exception);
            };

            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                StartPetShell(desktop);
            }
            base.OnFrameworkInitializationCompleted();
        }

        private void StartPetShell(IClassicDesktopStyleApplicationLifetime desktop)
        {
            CrashLogger.Stage = "InitializingApp";

            SettingsStore.ClearUserExitFlag();
            _settings = SettingsStore.Load();
            CrashLogger.CurrentSkinId = _settings.SkinId;
            _skinManager = new SkinManager();
            _poller = new OrcaPoller();
            _stateWatcher = new StateFileWatcher(_settings.StateFilePath);
            _controller = new PetController(_settings, _skinManager, _stateWatcher.DismissedFailuresFilePath);
            _petWindow = new PetWindow(_settings, _skinManager, IsSoftwareRender);
            _tray = new TrayIconHelper(_settings, _skinManager);

            RuntimeLogger.Info($"Startup(Avalonia): SoftwareRender={IsSoftwareRender}, MemLog={EnableMemLog}, Skin={_settings.SkinId}");

            // Timers
            _hideBubbleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
            _hideBubbleTimer.Tick += (_, _) =>
            {
                _hideBubbleTimer.Stop();
                if (!_isPetHovered && !_isBubbleHovered && !_isBubblePinnedByClick)
                    HideBubbleIfCreated();
            };

            _dndResumeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _dndResumeTimer.Tick += (_, _) =>
            {
                _controller.FlushDndSummaryIfReady(IsBubbleVisible(), _petWindow.IsVisible);
                if (!_controller.HasMissedDndEvents) _dndResumeTimer.Stop();
            };

            _dwellTimer = new DispatcherTimer();
            _dwellTimer.Tick += (_, _) =>
            {
                _dwellTimer.Stop();
                if (_pendingAutoSkin != null)
                {
                    SkinDefinition target = _pendingAutoSkin;
                    _pendingAutoSkin = null;
                    _petWindow.ApplySkinVisual(target);
                    _lastAutoSwitchUtc = DateTime.UtcNow;
                }
            };

            _fallbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(_settings.FallbackPollSeconds) };
            _fallbackTimer.Tick += (_, _) =>
            {
                if (!_stateWatcher.IsPluginActiveRecently(120))
                    TriggerCliFallbackPoll();
            };

            _dismissReloadRetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(440) };
            _dismissReloadRetryTimer.Tick += (_, _) =>
            {
                _dismissReloadRetryTimer.Stop();
                ReloadDismissedFailuresOnUi();
            };

            // Wire controller events
            _controller.ToastRequested += n =>
            {
                EnsureToast().ShowToast(_petWindow, n, _settings.PrivacyMode);
            };
            _controller.PinnedConfirmRequested += (count, summary, worktreeId, isPermission) =>
            {
                EnsureToast().ShowPinnedNeedsYou(_petWindow, count, summary, _settings.PrivacyMode, worktreeId, isPermission);
            };
            _controller.ClearPinnedNeedsYouRequested += () => _toastWindow?.ClearPinned();
            _controller.AttentionVisualChanged += (hasNeedsYou, unread) => _petWindow.SetAttentionVisual(hasNeedsYou, unread);
            _controller.CelebrateRequested += () => _petWindow.ApplyMood(_controller.CurrentMood);
            _controller.ErrorShakeRequested += () => _petWindow.ApplyMood(_controller.CurrentMood);
            _controller.PersistenceWarningRequested += msg =>
            {
                if (_petWindow != null && _petWindow.IsVisible && !string.IsNullOrWhiteSpace(msg))
                {
                    EnsureToast().ShowToast(_petWindow, new ToastNotification
                    {
                        EventType = "error",
                        WorkspaceName = "Orca Pet",
                        AgentLabel = "持久化",
                        Detail = msg
                    }, false);
                }
            };

            // Wire state watcher
            _stateWatcher.StateUpdated += snap => Dispatcher.UIThread.Post(() => ApplySnapshotOnUi(snap));
            _stateWatcher.DismissedFailuresChanged += () => Dispatcher.UIThread.Post(ReloadDismissedFailuresOnUi);
            _stateWatcher.Start();

            // Wire pet events
            _petWindow.MoodSampleRequested += () => _controller.AdvanceMood();
            _petWindow.HoverEntered += () =>
            {
                _isPetHovered = true;
                _petWindow.ApplyMood(_controller.SetPetHovered(true));
                ShowBubble();
            };
            _petWindow.HoverLeft += () =>
            {
                _isPetHovered = false;
                _petWindow.ApplyMood(_controller.SetPetHovered(false));
                ScheduleHideBubble();
            };
            _petWindow.DragStarted += () =>
            {
                _petWindow.ApplyMood(_controller.NotifyUserInteraction());
                HideBubbleIfCreated();
                HideToastIfCreated();
            };
            _petWindow.PetSingleClicked += () =>
            {
                _petWindow.ApplyMood(_controller.NotifyUserInteraction());
                if (_controller.HasWaitingConfirm)
                {
                    _isBubblePinnedByClick = false;
                    HideBubbleIfCreated();
                    FocusMostRelevantTarget();
                    return;
                }
                _petWindow.TriggerPoke();
                if (IsBubbleVisible() && _isBubblePinnedByClick)
                {
                    _isBubblePinnedByClick = false;
                    HideBubbleIfCreated();
                }
                else
                {
                    _isBubblePinnedByClick = true;
                    ShowBubble();
                }
            };
            _petWindow.PetDoubleClicked += () =>
            {
                _petWindow.ApplyMood(_controller.NotifyUserInteraction());
                _isBubblePinnedByClick = false;
                HideBubbleIfCreated();
                FocusMostRelevantTarget();
            };
            _petWindow.FocusOrcaRequested += () => PlatformInterop.FocusOrcaWindow();
            _petWindow.RefreshRequested += TriggerManualRefresh;
            _petWindow.SkinChangeRequested += ChangeManualSkin;
            _petWindow.CountStyleChangeRequested += cs =>
            {
                _settings.CountStyle = cs;
                SaveSettingsSelf();
                _petWindow.RefreshCountStyle();
            };
            _petWindow.AutoSwitchToggled += ToggleAutoSwitch;
            _petWindow.PrivacyModeToggled += TogglePrivacyMode;
            _petWindow.ManualDndToggled += ToggleManualDnd;
            _petWindow.MiniModeToggled += mini =>
            {
                _settings.MiniMode = mini;
                SaveSettingsSelf();
                _petWindow.ApplyMiniMode(mini);
            };
            _petWindow.ReloadSkinsRequested += ReloadSkins;
            _petWindow.StartToastToggled += v => ToggleToastFlag(() => _settings.ShowStartToast = v);
            _petWindow.ProgressToastToggled += v => ToggleToastFlag(() => _settings.ShowProgressToast = v);
            _petWindow.FinishToastToggled += v => ToggleToastFlag(() => _settings.ShowFinishToast = v);
            _petWindow.ResetPositionRequested += () => { _lastSelfSaveUtc = DateTime.UtcNow; _petWindow.ResetToBottomRight(); };
            _petWindow.HideRequested += TogglePetVisible;
            _petWindow.ExitRequested += () => ExitApp(desktop, "pet-menu");

            // Wire tray events
            _tray.TogglePetRequested += TogglePetVisible;
            _tray.FocusOrcaRequested += () => PlatformInterop.FocusOrcaWindow();
            _tray.RefreshRequested += TriggerManualRefresh;
            _tray.ResetPositionRequested += () =>
            {
                if (!_petWindow.IsVisible) TogglePetVisible();
                _lastSelfSaveUtc = DateTime.UtcNow;
                _petWindow.ResetToBottomRight();
            };
            _tray.SkinChangeRequested += ChangeManualSkin;
            _tray.AutoSwitchToggled += ToggleAutoSwitch;
            _tray.PrivacyModeToggled += TogglePrivacyMode;
            _tray.ManualDndToggled += ToggleManualDnd;
            _tray.ReloadSkinsRequested += ReloadSkins;
            _tray.StartToastToggled += v => ToggleToastFlag(() => _settings.ShowStartToast = v);
            _tray.ProgressToastToggled += v => ToggleToastFlag(() => _settings.ShowProgressToast = v);
            _tray.FinishToastToggled += v => ToggleToastFlag(() => _settings.ShowFinishToast = v);
            _tray.ExitRequested += () => ExitApp(desktop, "tray");

            // Watch orca-pet.cfg for hot updates from Orca sidebar panel
            StartCfgWatcher();

            _fallbackTimer.Start();
            _petWindow.Show();
            CrashLogger.Stage = "Running";
            _tray.SetPetVisibleState(true);

            StartMemLogTimer();

            // Initial sync
            PollSnapshot initial = _stateWatcher.TryReadSnapshot();
            if (initial != null && _stateWatcher.IsPluginActiveRecently(120))
                ApplySnapshotOnUi(initial);
            else
                TriggerCliFallbackPoll();
        }

        private void ApplySnapshotOnUi(PollSnapshot snap)
        {
            if (snap == null) return;
            _controller.ProcessSnapshot(snap, IsBubbleVisible(), _petWindow.IsVisible);
            if (_controller.HasMissedDndEvents && !_dndResumeTimer.IsEnabled)
                _dndResumeTimer.Start();

            ApplyAutoSwitchSkin(snap, false);
            var visibleFailed = _controller.CurrentVisibleFailedItems;
            _petWindow.ApplyMood(_controller.CurrentMood);
            _petWindow.ApplySnapshot(snap, visibleFailed.Count);
            _tray.UpdateStatus(snap.RunningCount, snap.Connected);
            if (IsBubbleVisible())
            {
                _bubbleWindow.UpdateSnapshot(snap, _settings, visibleFailed);
                _bubbleWindow.PositionNearPet(_petWindow);
            }
        }

        private void ApplyAutoSwitchSkin(PollSnapshot snap, bool immediate)
        {
            SkinDefinition desired = _skinManager.ResolveDesiredSkin(snap, _settings);
            if (desired == null) return;

            if (string.Equals(_petWindow.DisplayedSkinId, desired.Id, StringComparison.OrdinalIgnoreCase))
            {
                _pendingAutoSkin = null;
                _dwellTimer.Stop();
                return;
            }

            int minDwell = _settings.MinDwellSeconds;
            if (immediate || minDwell <= 0 || _lastAutoSwitchUtc == DateTime.MinValue)
            {
                _pendingAutoSkin = null;
                _dwellTimer.Stop();
                _petWindow.ApplySkinVisual(desired);
                _lastAutoSwitchUtc = DateTime.UtcNow;
                return;
            }

            double elapsed = (DateTime.UtcNow - _lastAutoSwitchUtc).TotalSeconds;
            if (elapsed >= minDwell)
            {
                _pendingAutoSkin = null;
                _dwellTimer.Stop();
                _petWindow.ApplySkinVisual(desired);
                _lastAutoSwitchUtc = DateTime.UtcNow;
            }
            else
            {
                _pendingAutoSkin = desired;
                _dwellTimer.Stop();
                _dwellTimer.Interval = TimeSpan.FromSeconds(Math.Max(0.2, minDwell - elapsed));
                _dwellTimer.Start();
            }
        }

        private void ChangeManualSkin(string skinId)
        {
            _settings.SkinId = skinId;
            SaveSettingsSelf();
            _pendingAutoSkin = null;
            _dwellTimer.Stop();
            _petWindow.ApplySkinVisual(_skinManager.GetById(skinId));
            _lastAutoSwitchUtc = DateTime.UtcNow;
            _tray.SyncChecks(_settings);
        }

        private void ToggleAutoSwitch(bool enabled)
        {
            _settings.AutoSwitch = enabled;
            SaveSettingsSelf();
            _petWindow.SyncMenuChecks();
            _tray.SyncChecks(_settings);
            ApplyAutoSwitchSkin(_controller.LatestSnapshot, true);
        }

        private void TogglePrivacyMode(bool enabled)
        {
            _settings.PrivacyMode = enabled;
            SaveSettingsSelf();
            _petWindow.SyncMenuChecks();
            _tray.SyncChecks(_settings);
            if (IsBubbleVisible()) _bubbleWindow.UpdateSnapshot(_controller.LatestSnapshot, _settings, _controller.CurrentVisibleFailedItems);
        }

        private void ToggleManualDnd(bool enabled)
        {
            _settings.ManualDnd = enabled;
            SaveSettingsSelf();
            _petWindow.SyncMenuChecks();
            _tray.SyncChecks(_settings);
            if (!enabled) _controller.FlushDndSummaryIfReady(IsBubbleVisible(), _petWindow.IsVisible);
        }

        private void ToggleToastFlag(Action setter)
        {
            setter();
            SaveSettingsSelf();
            _petWindow.SyncMenuChecks();
            _tray.SyncChecks(_settings);
        }

        private void ReloadSkins()
        {
            _skinManager.ReloadMetadata();
            _petWindow.RebuildSkinMenu();
            _tray.RebuildSkinMenu(_settings.SkinId);
            SkinDefinition desired = _skinManager.ResolveDesiredSkin(_controller.LatestSnapshot, _settings);
            if (desired != null) _petWindow.ApplySkinVisual(desired, forceReload: true);
        }

        private void TogglePetVisible()
        {
            if (_petWindow.IsVisible)
            {
                HideBubbleIfCreated();
                HideToastIfCreated();
                _petWindow.Hide();
                _tray.SetPetVisibleState(false);
            }
            else
            {
                _petWindow.Show();
                _petWindow.Topmost = true;
                _tray.SetPetVisibleState(true);
            }
        }

        private void TriggerCliFallbackPoll()
        {
            _poller.PollAsync(snap => Dispatcher.UIThread.Post(() =>
            {
                if (_stateWatcher.IsPluginActiveRecently(15)) return;
                ApplySnapshotOnUi(snap);
            }));
        }

        private void TriggerManualRefresh()
        {
            PollSnapshot fileSnap = _stateWatcher.TryReadSnapshot();
            if (fileSnap != null && _stateWatcher.IsPluginActiveRecently(120))
                ApplySnapshotOnUi(fileSnap);
            else
                _poller.PollAsync(snap => Dispatcher.UIThread.Post(() => ApplySnapshotOnUi(snap)));
        }

        private void FocusMostRelevantTarget()
        {
            string targetWt = _controller.ResolveMostRelevantWorktreeId();
            if (!string.IsNullOrWhiteSpace(targetWt))
                PlatformInterop.ActivateWorktreeAndFocusOrca(targetWt);
            else
                PlatformInterop.FocusOrcaWindow();
        }

        private bool IsBubbleVisible() => _bubbleWindow != null && _bubbleWindow.IsVisible;
        private void HideBubbleIfCreated() { if (_bubbleWindow != null && _bubbleWindow.IsVisible) _bubbleWindow.Hide(); }
        private void HideToastIfCreated() { if (_toastWindow != null && _toastWindow.IsVisible) _toastWindow.Hide(); }

        private void ShowBubble()
        {
            _hideBubbleTimer.Stop();
            if (!_petWindow.IsVisible) return;
            HideToastIfCreated();
            var bw = EnsureBubble();
            bw.UpdateSnapshot(_controller.LatestSnapshot, _settings, _controller.CurrentVisibleFailedItems);
            if (!bw.IsVisible) bw.Show();
            bw.PositionNearPet(_petWindow);
        }

        private void ScheduleHideBubble()
        {
            _hideBubbleTimer.Stop();
            _hideBubbleTimer.Start();
        }

        private BubbleWindow EnsureBubble()
        {
            if (_bubbleWindow != null) return _bubbleWindow;
            _bubbleWindow = new BubbleWindow();
            _bubbleWindow.HoverEntered += () => { _isBubbleHovered = true; _hideBubbleTimer.Stop(); };
            _bubbleWindow.HoverLeft += () => { _isBubbleHovered = false; ScheduleHideBubble(); };
            _bubbleWindow.ItemClicked += item =>
            {
                _isBubblePinnedByClick = false;
                _bubbleWindow.Hide();
                if (item != null && !string.IsNullOrWhiteSpace(item.WorktreeId))
                    PlatformInterop.ActivateWorktreeAndFocusOrca(item.WorktreeId);
                else
                    PlatformInterop.FocusOrcaWindow();
            };
            _bubbleWindow.FailedItemClicked += fail =>
            {
                DismissFailedItemOnUi(fail, refreshBubble: false);
                _isBubblePinnedByClick = false;
                _bubbleWindow.Hide();
                if (fail != null && !string.IsNullOrWhiteSpace(fail.WorktreeId))
                    PlatformInterop.ActivateWorktreeAndFocusOrca(fail.WorktreeId);
                else
                    PlatformInterop.FocusOrcaWindow();
            };
            _bubbleWindow.FailedItemDismissed += fail => DismissFailedItemOnUi(fail, refreshBubble: true);
            _bubbleWindow.DismissAllFailedClicked += DismissAllFailedOnUi;
            _bubbleWindow.CopyErrorClicked += CopyToClipboard;
            _bubbleWindow.RetryClicked += TriggerManualRefresh;
            return _bubbleWindow;
        }

        private void DismissFailedItemOnUi(FailedTaskItem fail, bool refreshBubble)
        {
            if (fail == null) return;
            _lastSelfDismissUtc = DateTime.UtcNow;
            if (!_controller.DismissFailedItem(fail)) return;
            RefreshFailedVisualsOnUi(refreshBubble);
        }

        private void DismissAllFailedOnUi()
        {
            _lastSelfDismissUtc = DateTime.UtcNow;
            if (!_controller.DismissAllFailedItems()) return;
            RefreshFailedVisualsOnUi(refreshBubble: true);
        }

        private void ReloadDismissedFailuresOnUi()
        {
            double sinceSelfDismiss = (DateTime.UtcNow - _lastSelfDismissUtc).TotalMilliseconds;
            if (sinceSelfDismiss < 400)
            {
                int retryMs = Math.Max(80, (int)Math.Ceiling(400 - sinceSelfDismiss) + 40);
                _dismissReloadRetryTimer?.Stop();
                if (_dismissReloadRetryTimer != null)
                {
                    _dismissReloadRetryTimer.Interval = TimeSpan.FromMilliseconds(retryMs);
                    _dismissReloadRetryTimer.Start();
                }
                return;
            }
            if (_controller.ReloadDismissedFailures())
                RefreshFailedVisualsOnUi(refreshBubble: true);
        }

        private void RefreshFailedVisualsOnUi(bool refreshBubble)
        {
            var visibleFailed = _controller.CurrentVisibleFailedItems;
            _petWindow.SetFailedBadgeVisible(visibleFailed.Count > 0);
            if (refreshBubble && IsBubbleVisible())
            {
                _bubbleWindow.UpdateSnapshot(_controller.LatestSnapshot, _settings, visibleFailed);
                _bubbleWindow.PositionNearPet(_petWindow);
            }
        }

        private ToastWindow EnsureToast()
        {
            if (_toastWindow != null) return _toastWindow;
            _toastWindow = new ToastWindow();
            _toastWindow.ToastClicked += wt =>
            {
                if (!string.IsNullOrWhiteSpace(wt)) PlatformInterop.ActivateWorktreeAndFocusOrca(wt);
                else PlatformInterop.FocusOrcaWindow();
            };
            _toastWindow.CopyPayloadRequested += CopyToClipboard;
            _toastWindow.PinnedDismissed += () =>
            {
                bool hadNeedsYou = _controller.CurrentActiveNeedsYou.Count > 0;
                _controller.DismissCurrentPinnedConfirm();
                if (hadNeedsYou)
                    SaveSettingsSelf();
            };
            return _toastWindow;
        }

        private void CopyToClipboard(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            try
            {
                var cb = _petWindow?.Clipboard;
                if (cb != null) _ = cb.SetTextAsync(text);
            }
            catch { }
        }

        private void SaveSettingsSelf()
        {
            _lastSelfSaveUtc = DateTime.UtcNow;
            SettingsStore.Save(_settings);
        }

        private void StartCfgWatcher()
        {
            try
            {
                string cfgPath = SettingsStore.GetSettingsPath();
                string cfgDir = Path.GetDirectoryName(cfgPath);
                string cfgFile = Path.GetFileName(cfgPath);
                if (string.IsNullOrEmpty(cfgDir) || string.IsNullOrEmpty(cfgFile)) return;
                if (!Directory.Exists(cfgDir)) Directory.CreateDirectory(cfgDir);

                _cfgDebounce = new Timer(_ =>
                {
                    double sinceSelfSave = (DateTime.UtcNow - _lastSelfSaveUtc).TotalMilliseconds;
                    if (sinceSelfSave < 600)
                    {
                        int retryMs = Math.Max(80, (int)Math.Ceiling(600 - sinceSelfSave) + 40);
                        try { _cfgDebounce?.Change(retryMs, Timeout.Infinite); } catch { }
                        return;
                    }
                    Dispatcher.UIThread.Post(ReloadCfgOnUi);
                }, null, Timeout.Infinite, Timeout.Infinite);

                string fullCfgPath = Path.GetFullPath(cfgPath);
                bool IsTargetCfg(string p)
                {
                    if (string.IsNullOrEmpty(p)) return false;
                    try { return string.Equals(Path.GetFullPath(p), fullCfgPath, StringComparison.OrdinalIgnoreCase); }
                    catch { return false; }
                }

                _cfgWatcher = new FileSystemWatcher(cfgDir)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                _cfgWatcher.Changed += (_, e) => { if (IsTargetCfg(e.FullPath)) { try { _cfgDebounce.Change(80, Timeout.Infinite); } catch { } } };
                _cfgWatcher.Created += (_, e) => { if (IsTargetCfg(e.FullPath)) { try { _cfgDebounce.Change(80, Timeout.Infinite); } catch { } } };
                _cfgWatcher.Renamed += (_, e) => { if (IsTargetCfg(e.FullPath)) { try { _cfgDebounce.Change(80, Timeout.Infinite); } catch { } } };
            }
            catch { }
        }

        private void ReloadCfgOnUi()
        {
            AppSettings reloaded = SettingsStore.Load();
            bool skinChanged = !string.Equals(_settings.SkinId, reloaded.SkinId, StringComparison.OrdinalIgnoreCase);
            bool countStyleChanged = !string.Equals(_settings.CountStyle, reloaded.CountStyle, StringComparison.OrdinalIgnoreCase);
            bool miniChanged = _settings.MiniMode != reloaded.MiniMode;
            bool fallbackChanged = _settings.FallbackPollSeconds != reloaded.FallbackPollSeconds;

            bool toastChanged = _settings.ShowStartToast != reloaded.ShowStartToast
                || _settings.ShowProgressToast != reloaded.ShowProgressToast
                || _settings.ShowFinishToast != reloaded.ShowFinishToast;

            _settings.SkinId = reloaded.SkinId;
            _settings.CountStyle = reloaded.CountStyle;
            _settings.PanelTheme = reloaded.PanelTheme;
            _settings.PrivacyMode = reloaded.PrivacyMode;
            _settings.AutoDndFullscreen = reloaded.AutoDndFullscreen;
            _settings.ManualDnd = reloaded.ManualDnd;
            _settings.StuckMinutes = reloaded.StuckMinutes;
            _settings.AutoStart = reloaded.AutoStart;
            _settings.AutoSwitch = reloaded.AutoSwitch;
            _settings.MinDwellSeconds = reloaded.MinDwellSeconds;
            _settings.MiniMode = reloaded.MiniMode;
            _settings.FallbackPollSeconds = reloaded.FallbackPollSeconds;
            _settings.ShowStartToast = reloaded.ShowStartToast;
            _settings.ShowProgressToast = reloaded.ShowProgressToast;
            _settings.ShowFinishToast = reloaded.ShowFinishToast;

            if (reloaded.PendingReloadSkins)
            {
                _skinManager.ReloadMetadata();
                _petWindow.RebuildSkinMenu();
                _tray.RebuildSkinMenu(_settings.SkinId);
            }
            if (miniChanged) _petWindow.ApplyMiniMode(_settings.MiniMode);
            if (countStyleChanged) _petWindow.RefreshCountStyle();
            if (reloaded.PendingResetPosition) { _lastSelfSaveUtc = DateTime.UtcNow; _petWindow.ResetToBottomRight(); }
            if (reloaded.PendingReloadSkins) SaveSettingsSelf();

            _petWindow.SyncMenuChecks();
            _tray.SyncChecks(_settings);
            if (IsBubbleVisible()) _bubbleWindow.UpdateSnapshot(_controller.LatestSnapshot, _settings, _controller.CurrentVisibleFailedItems);
            _controller.FlushDndSummaryIfReady(IsBubbleVisible(), _petWindow.IsVisible);

            if (skinChanged)
            {
                _pendingAutoSkin = null;
                _dwellTimer.Stop();
                _lastAutoSwitchUtc = DateTime.UtcNow;
                _petWindow.ApplySkinVisual(_skinManager.GetById(_settings.SkinId), forceReload: true);
            }
            else
                ApplyAutoSwitchSkin(_controller.LatestSnapshot, true);

            if (skinChanged || countStyleChanged || miniChanged || toastChanged)
            {
                RuntimeLogger.Info($"Hot-reloaded cfg: Skin={_settings.SkinId}, CountStyle={_settings.CountStyle}, MiniMode={_settings.MiniMode}, Toasts={_settings.ShowStartToast}/{_settings.ShowProgressToast}/{_settings.ShowFinishToast}");
            }

            if (fallbackChanged)
            {
                _fallbackTimer.Interval = TimeSpan.FromSeconds(_settings.FallbackPollSeconds);
                RuntimeLogger.Info("Hot-updated FallbackPollSeconds=" + _settings.FallbackPollSeconds);
            }
        }

        private void StartMemLogTimer()
        {
            int step = 0;
            _memLogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _memLogTimer.Tick += (_, _) =>
            {
                step++;
                if (step == 1)
                {
                    GC.Collect(2, GCCollectionMode.Aggressive, true, true);
                    LogMemSnapshot("startup+5s");
                    if (!EnableMemLog) _memLogTimer.Stop();
                    else _memLogTimer.Interval = TimeSpan.FromSeconds(25);
                }
                else if (step == 2)
                {
                    LogMemSnapshot("startup+30s");
                    _memLogTimer.Interval = TimeSpan.FromSeconds(90);
                }
                else
                {
                    LogMemSnapshot("steady");
                    _memLogTimer.Interval = TimeSpan.FromSeconds(120);
                }
            };
            _memLogTimer.Start();
        }

        private static void LogMemSnapshot(string tag)
        {
            try
            {
                using var proc = Process.GetCurrentProcess();
                double wsMb = proc.WorkingSet64 / (1024.0 * 1024.0);
                double privMb = proc.PrivateMemorySize64 / (1024.0 * 1024.0);
                double gcMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
                uint gdi = PlatformInterop.GetGdiObjectCount();
                uint user = PlatformInterop.GetUserObjectCount();
                var gpuMods = new List<string>();
                try
                {
                    foreach (ProcessModule m in proc.Modules)
                    {
                        string mn = m.ModuleName ?? "";
                        if (mn.IndexOf("d3d", StringComparison.OrdinalIgnoreCase) >= 0
                            || mn.IndexOf("warp", StringComparison.OrdinalIgnoreCase) >= 0
                            || mn.IndexOf("dxgi", StringComparison.OrdinalIgnoreCase) >= 0
                            || mn.IndexOf("libGLES", StringComparison.OrdinalIgnoreCase) >= 0)
                            gpuMods.Add(mn);
                    }
                }
                catch { }

                RuntimeLogger.Info(
                    $"MEMLOG[{tag}]: Private={privMb:F1} MB, WS={wsMb:F1} MB, GcHeap={gcMb:F1} MB " +
                    $"(Gen0/1/2={GC.CollectionCount(0)}/{GC.CollectionCount(1)}/{GC.CollectionCount(2)}, ServerGC={System.Runtime.GCSettings.IsServerGC}), " +
                    $"Handles={proc.HandleCount}, GDI={gdi}, USER={user}, SoftwareRender={IsSoftwareRender}, GPU=[{string.Join(",", gpuMods)}]");
            }
            catch { }
        }

        private void ExitApp(IClassicDesktopStyleApplicationLifetime desktop, string reason = "user")
        {
            CrashLogger.Stage = "ShuttingDown";
            SettingsStore.WriteUserExitFlag(reason);
            _dwellTimer?.Stop();
            _fallbackTimer?.Stop();
            _dndResumeTimer?.Stop();
            _memLogTimer?.Stop();
            _dismissReloadRetryTimer?.Stop();
            try { _cfgWatcher?.Dispose(); } catch { }
            try { _cfgDebounce?.Dispose(); } catch { }
            _stateWatcher?.Dispose();
            _tray?.Dispose();
            _toastWindow?.Close();
            _bubbleWindow?.Close();
            _petWindow?.Close();
            desktop.Shutdown(0);
        }
    }
}
