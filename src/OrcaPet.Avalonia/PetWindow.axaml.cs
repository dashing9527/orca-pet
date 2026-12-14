using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using OrcaPet.Core;

namespace OrcaPet.Avalonia
{
    public class PetWindow : Window
    {
        private const double BaseWidth = 108;
        private const double BaseHeight = 112;

        private readonly LayoutTransformControl _miniHost;
        private readonly ScaleTransform _miniScale;
        private readonly Grid _rootGrid;
        private readonly PetVisualControl _visual;
        private readonly Canvas _stardustOverlay;
        private readonly Border _statusPill;
        private readonly StackPanel _statusDotsPanel;
        private readonly TextBlock _statusPillText;
        private readonly StackPanel _badgeStackPanel;
        private readonly Border _failBadge;
        private readonly DispatcherTimer _animTimer;
        private readonly AppSettings _settings;
        private readonly SkinManager _skinManager;

        private string _displayedSkinId;
        private PollSnapshot _lastSnapshot;
        private int _waitingConfirmCount;
        private string _lastCountRenderSig = "";

        private PixelPoint _dragStartScreen;
        private PixelPoint _dragStartWindow;
        private bool _isPointerDown;
        private bool _isDragging;
        private DateTime _lastClickUtc = DateTime.MinValue;

        private MenuItem _miSkinRoot;
        private MenuItem _miCountA;
        private MenuItem _miCountB;
        private MenuItem _miCountC;
        private MenuItem _miAutoSwitch;
        private MenuItem _miPrivacyMode;
        private MenuItem _miManualDnd;
        private MenuItem _miMiniMode;
        private MenuItem _miStartToast;
        private MenuItem _miProgressToast;
        private MenuItem _miFinishToast;

        public string DisplayedSkinId => _displayedSkinId;

        public event Action HoverEntered;
        public event Action HoverLeft;
        public event Action PetSingleClicked;
        public event Action PetDoubleClicked;
        public event Action DragStarted;
        public event Func<PetMoodSnapshot> MoodSampleRequested;
        public event Action<string> SkinChangeRequested;
        public event Action<string> CountStyleChangeRequested;
        public event Action<bool> PrivacyModeToggled;
        public event Action<bool> ManualDndToggled;
        public event Action<bool> AutoSwitchToggled;
        public event Action<bool> MiniModeToggled;
        public event Action ReloadSkinsRequested;
        public event Action<bool> StartToastToggled;
        public event Action<bool> ProgressToastToggled;
        public event Action<bool> FinishToastToggled;
        public event Action RefreshRequested;
        public event Action HideRequested;
        public event Action FocusOrcaRequested;
        public event Action ResetPositionRequested;
        public event Action ExitRequested;

        public PetWindow(AppSettings settings, SkinManager skinManager, bool isSoftwareMode)
        {
            _settings = settings;
            _skinManager = skinManager;

            Title = "Orca Pet";
            Width = BaseWidth;
            Height = BaseHeight;
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            CanResize = false;

            _rootGrid = new Grid
            {
                Width = BaseWidth,
                Height = BaseHeight,
                Background = Brushes.Transparent,
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            // Transparent hit area for reliable drag & hover
            var hitArea = new Border
            {
                Width = 88,
                Height = 92,
                CornerRadius = new CornerRadius(44),
                Background = UiPalette.HitTestAlpha,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 4, 0, 0)
            };
            _rootGrid.Children.Add(hitArea);

            SkinDefinition initialSkin = _skinManager.GetById(settings.SkinId);
            var initialFrames = LoadedAvaloniaSkinFrames.Load(_skinManager.ResolveFramePaths(initialSkin));
            _displayedSkinId = initialSkin != null ? initialSkin.Id : "orca";

            _visual = new PetVisualControl(initialSkin, initialFrames)
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 2, 0, 0),
                IsHitTestVisible = false
            };
            _rootGrid.Children.Add(_visual);

            _stardustOverlay = new Canvas
            {
                Width = BaseWidth,
                Height = BaseHeight,
                IsHitTestVisible = false,
                IsVisible = false
            };
            _rootGrid.Children.Add(_stardustOverlay);

            // Style A: under-foot frosted status pill
            _statusDotsPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            _statusPillText = new TextBlock
            {
                Text = "",
                FontFamily = UiPalette.SansFont,
                FontWeight = FontWeight.SemiBold,
                FontSize = 9.5,
                Foreground = UiPalette.LightText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0)
            };
            var pillRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            pillRow.Children.Add(_statusDotsPanel);
            pillRow.Children.Add(_statusPillText);

            _statusPill = new Border
            {
                Height = 18,
                MaxWidth = 102,
                Padding = new Thickness(6, 0, 6, 0),
                CornerRadius = new CornerRadius(9),
                Background = UiPalette.PillBg,
                BorderBrush = UiPalette.PillBorderSlate,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 4),
                IsVisible = false,
                Child = pillRow
            };
            _rootGrid.Children.Add(_statusPill);

            // Style C: stacked mini agent badges
            _badgeStackPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                MaxWidth = 102,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 3),
                IsVisible = false
            };
            _rootGrid.Children.Add(_badgeStackPanel);

            // Red '!' failure badge
            _failBadge = new Border
            {
                Width = 17,
                Height = 17,
                CornerRadius = new CornerRadius(8.5),
                Background = UiPalette.Coral,
                BorderBrush = UiPalette.DarkInk,
                BorderThickness = new Thickness(1.3),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(8, 6, 0, 0),
                IsVisible = false,
                Child = new TextBlock
                {
                    Text = "!",
                    FontFamily = UiPalette.SansFont,
                    FontWeight = FontWeight.Bold,
                    FontSize = 11,
                    Foreground = UiPalette.DarkInk,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            _rootGrid.Children.Add(_failBadge);

            _miniScale = new ScaleTransform(1.0, 1.0);
            _miniHost = new LayoutTransformControl
            {
                LayoutTransform = _miniScale,
                Child = _rootGrid
            };
            Content = _miniHost;

            ApplyMiniMode(settings.MiniMode);
            BuildContextMenu();

            PointerPressed += OnPetPointerPressed;
            PointerMoved += OnPetPointerMoved;
            PointerReleased += OnPetPointerReleased;
            PointerEntered += OnPetPointerEntered;
            PointerExited += OnPetPointerExited;

            int busyMs = isSoftwareMode ? 120 : 100;
            int awakeMs = isSoftwareMode ? 180 : 125;
            int sleepMs = isSoftwareMode ? 1000 : 600;

            _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(awakeMs) };
            _animTimer.Tick += (_, _) =>
            {
                if (MoodSampleRequested != null)
                    _visual.ApplyMood(MoodSampleRequested.Invoke());
                double dt = _animTimer.Interval.TotalSeconds;
                _visual.Tick(dt);
                int desiredMs = _visual.IsBusy ? busyMs : (_visual.IsSleeping ? sleepMs : awakeMs);
                if ((int)_animTimer.Interval.TotalMilliseconds != desiredMs)
                    _animTimer.Interval = TimeSpan.FromMilliseconds(desiredMs);
            };

            Opened += (_, _) =>
            {
                if (settings.HasSavedPosition)
                {
                    Position = new PixelPoint((int)Math.Round(settings.Left), (int)Math.Round(settings.Top));
                    ClampToWorkArea();
                }
                else
                {
                    ResetToBottomRight();
                }
                _animTimer.Start();
            };

            PropertyChanged += (_, e) =>
            {
                if (e.Property == IsVisibleProperty)
                {
                    if (IsVisible) _animTimer.Start();
                    else _animTimer.Stop();
                }
            };

            Closed += (_, _) =>
            {
                _animTimer.Stop();
                _visual.Dispose();
            };
        }

        public void ApplySnapshot(PollSnapshot snapshot, int visibleFailedCount = -1)
        {
            if (snapshot == null) return;
            _lastSnapshot = snapshot;
            int count = snapshot.RunningCount;
            _visual.SetState(count > 0, snapshot.Connected);
            bool hasFailed = visibleFailedCount >= 0
                ? visibleFailedCount > 0
                : (snapshot.FailedItems != null && snapshot.FailedItems.Count > 0);
            _failBadge.IsVisible = hasFailed;
            RenderRunningCount(snapshot);
        }

        public void SetFailedBadgeVisible(bool visible)
        {
            _failBadge.IsVisible = visible;
        }

        public void RefreshCountStyle()
        {
            if (_lastSnapshot != null) RenderRunningCount(_lastSnapshot);
            SyncMenuChecks();
        }

        public void ApplyMood(PetMoodSnapshot mood)
        {
            _waitingConfirmCount = mood.WaitingConfirmCount;
            _visual.ApplyMood(mood);
            if (_lastSnapshot != null) RenderRunningCount(_lastSnapshot);
        }

        public void TriggerPoke() => _visual.TriggerPoke();
        public void TriggerCelebrate() => _visual.TriggerCelebrate(3.5);
        public void TriggerErrorShake() => _visual.TriggerErrorShake(4.0);
        public void SetAttentionVisual(bool hasNeedsYou, int unreadOnlyCount) => _visual.SetAttention(hasNeedsYou, unreadOnlyCount);

        public void ApplyMiniMode(bool mini)
        {
            double scale = mini ? 0.68 : 1.0;
            _miniScale.ScaleX = scale;
            _miniScale.ScaleY = scale;
            Width = Math.Round(BaseWidth * scale);
            Height = Math.Round(BaseHeight * scale);
            ClampToWorkArea();
            SyncMenuChecks();
        }

        public void ApplySkinVisual(SkinDefinition skin, bool forceReload = false)
        {
            if (skin == null) return;
            if (!forceReload && string.Equals(_displayedSkinId, skin.Id, StringComparison.OrdinalIgnoreCase))
                return;

            CrashLogger.Stage = "LoadingSkin:" + skin.Id;
            CrashLogger.CurrentSkinId = skin.Id;
            var frames = LoadedAvaloniaSkinFrames.Load(_skinManager.ResolveFramePaths(skin));
            _displayedSkinId = skin.Id;
            _visual.ApplySkin(skin, frames);
            SyncMenuChecks();
        }

        public void ResetToBottomRight()
        {
            PixelRect area = GetCurrentWorkArea();
            double scaling = RenderScaling > 0 ? RenderScaling : 1.0;
            int pw = (int)Math.Round(Width * scaling);
            int ph = (int)Math.Round(Height * scaling);
            int x = area.Right - pw - (int)Math.Round(24 * scaling);
            int y = area.Bottom - ph - (int)Math.Round(24 * scaling);
            Position = new PixelPoint(x, y);
            _settings.Left = x;
            _settings.Top = y;
            _settings.HasSavedPosition = true;
            SettingsStore.Save(_settings);
        }

        public PixelRect GetCurrentWorkArea()
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            return screen != null ? screen.WorkingArea : new PixelRect(0, 0, 1920, 1040);
        }

        private void ClampToWorkArea()
        {
            PixelRect area = GetCurrentWorkArea();
            double scaling = RenderScaling > 0 ? RenderScaling : 1.0;
            int pw = (int)Math.Round(Width * scaling);
            int ph = (int)Math.Round(Height * scaling);

            int x = Math.Clamp(Position.X, area.X, Math.Max(area.X, area.Right - pw));
            int y = Math.Clamp(Position.Y, area.Y, Math.Max(area.Y, area.Bottom - ph));
            if (x != Position.X || y != Position.Y)
                Position = new PixelPoint(x, y);
        }

        private void RenderRunningCount(PollSnapshot snapshot)
        {
            int count = snapshot?.RunningCount ?? 0;
            bool connected = snapshot == null || snapshot.Connected;
            string style = (_settings.CountStyle ?? "A").Trim().ToUpperInvariant();

            string sig = $"{style}|{count}|{connected}|{_waitingConfirmCount}";
            if (style == "C" && count > 0 && snapshot?.ActiveItems != null)
            {
                int lim = Math.Min(5, snapshot.ActiveItems.Count);
                for (int i = 0; i < lim; i++) sig += "|" + snapshot.ActiveItems[i].ShortAgentLabel;
            }
            if (sig == _lastCountRenderSig) return;
            _lastCountRenderSig = sig;

            _statusDotsPanel.Children.Clear();
            _stardustOverlay.Children.Clear();
            _badgeStackPanel.Children.Clear();
            _statusPill.IsVisible = false;
            _stardustOverlay.IsVisible = false;
            _badgeStackPanel.IsVisible = false;

            if (!connected && count == 0)
            {
                _statusDotsPanel.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = UiPalette.Amber, VerticalAlignment = VerticalAlignment.Center });
                _statusPillText.Text = "离线";
                _statusPillText.Margin = new Thickness(4, 0, 0, 0);
                _statusPillText.Foreground = UiPalette.YellowSoft;
                _statusPill.BorderBrush = UiPalette.PillBorderAmber;
                _statusPill.IsVisible = true;
                return;
            }

            if (count <= 0)
            {
                if (_waitingConfirmCount > 0)
                {
                    _statusDotsPanel.Children.Add(new Ellipse { Width = 5, Height = 5, Fill = UiPalette.Amber, VerticalAlignment = VerticalAlignment.Center });
                    _statusPillText.Text = _waitingConfirmCount > 1 ? $"待确认 {_waitingConfirmCount}" : "待确认";
                    _statusPillText.Margin = new Thickness(4, 0, 0, 0);
                    _statusPillText.Foreground = UiPalette.YellowSoft;
                    _statusPill.BorderBrush = UiPalette.PillBorderAmber;
                    _statusPill.IsVisible = true;
                }
                return;
            }

            const int MaxIcons = 5;
            int shown = Math.Min(MaxIcons, count);
            int overflow = count > MaxIcons ? (count - MaxIcons) : 0;

            if (style == "B")
            {
                double[,] anchors = { { 86, 18 }, { 94, 42 }, { 12, 46 }, { 84, 64 }, { 16, 20 } };
                IBrush[] orbBrushes = { UiPalette.Teal, UiPalette.Sky, UiPalette.Amber, UiPalette.Violet, UiPalette.Emerald };
                for (int i = 0; i < shown; i++)
                {
                    var orb = new Ellipse
                    {
                        Width = 7,
                        Height = 7,
                        Fill = orbBrushes[i % orbBrushes.Length],
                        Stroke = UiPalette.DarkInk,
                        StrokeThickness = 0.8
                    };
                    Canvas.SetLeft(orb, anchors[i, 0]);
                    Canvas.SetTop(orb, anchors[i, 1]);
                    _stardustOverlay.Children.Add(orb);
                }
                _stardustOverlay.IsVisible = true;

                if (overflow > 0)
                {
                    _statusPillText.Text = "+" + overflow;
                    _statusPillText.Margin = new Thickness(0);
                    _statusPillText.Foreground = UiPalette.LightText;
                    _statusPill.BorderBrush = UiPalette.PillBorderTeal;
                    _statusPill.IsVisible = true;
                }
                return;
            }

            if (style == "C")
            {
                for (int i = 0; i < shown; i++)
                {
                    string agentLabel = (snapshot.ActiveItems != null && i < snapshot.ActiveItems.Count)
                        ? snapshot.ActiveItems[i].ShortAgentLabel : "a";
                    var chip = new Border
                    {
                        Width = 16,
                        Height = 16,
                        CornerRadius = new CornerRadius(8),
                        Background = GetAgentChipBrush(agentLabel),
                        BorderBrush = UiPalette.DarkInk,
                        BorderThickness = new Thickness(1.4),
                        Margin = new Thickness(i == 0 ? 0 : -4, 0, 0, 0),
                        Child = new TextBlock
                        {
                            Text = GetAgentChipLetter(agentLabel),
                            FontFamily = UiPalette.SansFont,
                            FontWeight = FontWeight.Bold,
                            FontSize = 8.5,
                            Foreground = UiPalette.DarkInk,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    };
                    _badgeStackPanel.Children.Add(chip);
                }

                if (overflow > 0)
                {
                    _badgeStackPanel.Children.Add(new Border
                    {
                        Height = 16,
                        Padding = new Thickness(4, 0, 4, 0),
                        CornerRadius = new CornerRadius(8),
                        Background = UiPalette.PillBgDeep,
                        BorderBrush = UiPalette.PillBorderTeal,
                        BorderThickness = new Thickness(1),
                        Margin = new Thickness(2, 0, 0, 0),
                        Child = new TextBlock
                        {
                            Text = "+" + overflow,
                            FontFamily = UiPalette.SansFont,
                            FontWeight = FontWeight.SemiBold,
                            FontSize = 9,
                            Foreground = UiPalette.LightText,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    });
                }
                _badgeStackPanel.IsVisible = true;
                return;
            }

            // Style A (default): up to 5 teal dots + count / "+N"
            for (int i = 0; i < shown; i++)
            {
                _statusDotsPanel.Children.Add(new Ellipse
                {
                    Width = 5,
                    Height = 5,
                    Fill = UiPalette.Teal,
                    Margin = new Thickness(i == 0 ? 0 : 2.5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            }
            _statusPillText.Text = overflow > 0 ? ("+" + overflow) : count.ToString();
            _statusPillText.Margin = new Thickness(4, 0, 0, 0);
            _statusPillText.Foreground = UiPalette.LightText;
            _statusPill.BorderBrush = UiPalette.PillBorderTeal;
            _statusPill.IsVisible = true;
        }

        private static IBrush GetAgentChipBrush(string shortAgent)
        {
            string s = (shortAgent ?? "").ToLowerInvariant();
            if (s == "claude") return UiPalette.Orange;
            if (s == "codex") return UiPalette.Violet;
            if (s == "terminal") return UiPalette.Sky;
            return UiPalette.Teal;
        }

        private static string GetAgentChipLetter(string shortAgent)
        {
            string s = (shortAgent ?? "").Trim().ToLowerInvariant();
            if (s == "claude") return "C";
            if (s == "codex") return "X";
            if (s == "terminal") return "T";
            return s.Length > 0 ? s.Substring(0, 1).ToUpperInvariant() : "A";
        }

        private void OnPetPointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            _isPointerDown = true;
            _isDragging = false;
            _dragStartScreen = this.PointToScreen(e.GetPosition(this));
            _dragStartWindow = Position;
            e.Pointer.Capture(_rootGrid);
        }

        private void OnPetPointerMoved(object sender, PointerEventArgs e)
        {
            if (!_isPointerDown) return;
            PixelPoint cur = this.PointToScreen(e.GetPosition(this));
            int dx = cur.X - _dragStartScreen.X;
            int dy = cur.Y - _dragStartScreen.Y;
            if (!_isDragging && (Math.Abs(dx) > 4 || Math.Abs(dy) > 4))
            {
                _isDragging = true;
                _visual.SetDragging(true);
                DragStarted?.Invoke();
            }
            if (_isDragging)
            {
                Position = new PixelPoint(_dragStartWindow.X + dx, _dragStartWindow.Y + dy);
            }
        }

        private void OnPetPointerReleased(object sender, PointerReleasedEventArgs e)
        {
            if (!_isPointerDown) return;
            _isPointerDown = false;
            e.Pointer.Capture(null);

            if (_isDragging)
            {
                _isDragging = false;
                _visual.SetDragging(false);
                ClampToWorkArea();
                _settings.Left = Position.X;
                _settings.Top = Position.Y;
                _settings.HasSavedPosition = true;
                SettingsStore.Save(_settings);
                return;
            }

            DateTime now = DateTime.UtcNow;
            if ((now - _lastClickUtc).TotalMilliseconds <= 320)
            {
                _lastClickUtc = DateTime.MinValue;
                PetDoubleClicked?.Invoke();
            }
            else
            {
                _lastClickUtc = now;
                PetSingleClicked?.Invoke();
            }
        }

        private void OnPetPointerEntered(object sender, PointerEventArgs e)
        {
            _visual.SetHovered(true);
            HoverEntered?.Invoke();
        }

        private void OnPetPointerExited(object sender, PointerEventArgs e)
        {
            _visual.SetHovered(false);
            HoverLeft?.Invoke();
        }

        private void BuildContextMenu()
        {
            var menu = new ContextMenu();

            var miFocus = new MenuItem { Header = "聚焦 Orca 窗口" };
            miFocus.Click += (_, _) => FocusOrcaRequested?.Invoke();
            menu.Items.Add(miFocus);

            var miRefresh = new MenuItem { Header = "立即刷新" };
            miRefresh.Click += (_, _) => RefreshRequested?.Invoke();
            menu.Items.Add(miRefresh);

            menu.Items.Add(new Separator());

            _miSkinRoot = new MenuItem { Header = "切换形象" };
            RebuildSkinMenu();
            menu.Items.Add(_miSkinRoot);

            var miCountRoot = new MenuItem { Header = "运行数样式" };
            _miCountA = new MenuItem { Header = "A · 胶囊（默认）", ToggleType = MenuItemToggleType.Radio };
            _miCountA.Click += (_, _) => CountStyleChangeRequested?.Invoke("A");
            _miCountB = new MenuItem { Header = "B · 星尘环绕", ToggleType = MenuItemToggleType.Radio };
            _miCountB.Click += (_, _) => CountStyleChangeRequested?.Invoke("B");
            _miCountC = new MenuItem { Header = "C · 迷你徽章", ToggleType = MenuItemToggleType.Radio };
            _miCountC.Click += (_, _) => CountStyleChangeRequested?.Invoke("C");
            miCountRoot.Items.Add(_miCountA);
            miCountRoot.Items.Add(_miCountB);
            miCountRoot.Items.Add(_miCountC);
            menu.Items.Add(miCountRoot);

            _miAutoSwitch = new MenuItem { Header = "按干活对象自动换肤", ToggleType = MenuItemToggleType.CheckBox };
            _miAutoSwitch.Click += (_, _) => AutoSwitchToggled?.Invoke(_miAutoSwitch.IsChecked);
            menu.Items.Add(_miAutoSwitch);

            _miPrivacyMode = new MenuItem { Header = "隐私 / 演示模式（打码）", ToggleType = MenuItemToggleType.CheckBox };
            _miPrivacyMode.Click += (_, _) => PrivacyModeToggled?.Invoke(_miPrivacyMode.IsChecked);
            menu.Items.Add(_miPrivacyMode);

            _miManualDnd = new MenuItem { Header = "勿扰模式（暂停冒泡）", ToggleType = MenuItemToggleType.CheckBox };
            _miManualDnd.Click += (_, _) => ManualDndToggled?.Invoke(_miManualDnd.IsChecked);
            menu.Items.Add(_miManualDnd);

            _miMiniMode = new MenuItem { Header = "迷你模式（小尺寸）", ToggleType = MenuItemToggleType.CheckBox };
            _miMiniMode.Click += (_, _) => MiniModeToggled?.Invoke(_miMiniMode.IsChecked);
            menu.Items.Add(_miMiniMode);

            var miToastRoot = new MenuItem { Header = "自动冒泡提醒" };
            _miStartToast = new MenuItem { Header = "新任务开始时冒泡", ToggleType = MenuItemToggleType.CheckBox };
            _miStartToast.Click += (_, _) => StartToastToggled?.Invoke(_miStartToast.IsChecked);
            _miProgressToast = new MenuItem { Header = "中途工具进展冒泡", ToggleType = MenuItemToggleType.CheckBox };
            _miProgressToast.Click += (_, _) => ProgressToastToggled?.Invoke(_miProgressToast.IsChecked);
            _miFinishToast = new MenuItem { Header = "任务结束/报错提示", ToggleType = MenuItemToggleType.CheckBox };
            _miFinishToast.Click += (_, _) => FinishToastToggled?.Invoke(_miFinishToast.IsChecked);
            miToastRoot.Items.Add(_miStartToast);
            miToastRoot.Items.Add(_miProgressToast);
            miToastRoot.Items.Add(_miFinishToast);
            menu.Items.Add(miToastRoot);

            menu.Items.Add(new Separator());

            var miReset = new MenuItem { Header = "重置到右下角" };
            miReset.Click += (_, _) => ResetPositionRequested?.Invoke();
            menu.Items.Add(miReset);

            var miHide = new MenuItem { Header = "隐藏宠物（可从托盘恢复）" };
            miHide.Click += (_, _) => HideRequested?.Invoke();
            menu.Items.Add(miHide);

            var miExit = new MenuItem { Header = "退出" };
            miExit.Click += (_, _) => ExitRequested?.Invoke();
            menu.Items.Add(miExit);

            _rootGrid.ContextMenu = menu;
            SyncMenuChecks();
        }

        public void RebuildSkinMenu()
        {
            if (_miSkinRoot == null) return;
            _miSkinRoot.Items.Clear();
            for (int i = 0; i < _skinManager.Skins.Count; i++)
            {
                SkinDefinition skin = _skinManager.Skins[i];
                string id = skin.Id;
                string label = skin.ForTargets.Count > 0 ? $"{skin.DisplayName}  [{skin.ForTargets[0]}]" : skin.DisplayName;
                var item = new MenuItem
                {
                    Header = label,
                    Tag = id,
                    ToggleType = MenuItemToggleType.Radio,
                    IsChecked = string.Equals(id, _settings.SkinId, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => SkinChangeRequested?.Invoke(id);
                _miSkinRoot.Items.Add(item);
            }
            _miSkinRoot.Items.Add(new Separator());
            var miReload = new MenuItem { Header = "重新扫描 bin\\skins\\" };
            miReload.Click += (_, _) => ReloadSkinsRequested?.Invoke();
            _miSkinRoot.Items.Add(miReload);
        }

        public void SyncMenuChecks()
        {
            if (_miSkinRoot != null)
            {
                foreach (var obj in _miSkinRoot.Items)
                {
                    if (obj is MenuItem mi && mi.Tag is string id)
                        mi.IsChecked = string.Equals(id, _settings.SkinId, StringComparison.OrdinalIgnoreCase);
                }
            }
            string cs = (_settings.CountStyle ?? "A").Trim().ToUpperInvariant();
            if (_miCountA != null) _miCountA.IsChecked = cs == "A";
            if (_miCountB != null) _miCountB.IsChecked = cs == "B";
            if (_miCountC != null) _miCountC.IsChecked = cs == "C";
            if (_miAutoSwitch != null) _miAutoSwitch.IsChecked = _settings.AutoSwitch;
            if (_miPrivacyMode != null) _miPrivacyMode.IsChecked = _settings.PrivacyMode;
            if (_miManualDnd != null) _miManualDnd.IsChecked = _settings.ManualDnd;
            if (_miMiniMode != null) _miMiniMode.IsChecked = _settings.MiniMode;
            if (_miStartToast != null) _miStartToast.IsChecked = _settings.ShowStartToast;
            if (_miProgressToast != null) _miProgressToast.IsChecked = _settings.ShowProgressToast;
            if (_miFinishToast != null) _miFinishToast.IsChecked = _settings.ShowFinishToast;
        }
    }
}
