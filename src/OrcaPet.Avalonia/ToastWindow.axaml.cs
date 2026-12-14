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
    public class ToastWindow : Window
    {
        private readonly Border _card;
        private readonly Ellipse _dot;
        private readonly TextBlock _headline;
        private readonly TextBlock _subline;
        private readonly Border _copyBtn;
        private readonly TextBlock _copyLabel;
        private readonly TextBlock _closeBtn;
        private readonly DispatcherTimer _autoHideTimer;

        private bool _isPinned;
        private string _targetWorktreeId;
        private string _copyPayload;

        public event Action<string> ToastClicked;
        public event Action<string> CopyPayloadRequested;
        public event Action PinnedDismissed;

        public bool IsPinned => _isPinned && IsVisible;

        public ToastWindow()
        {
            Title = "Orca Pet Toast";
            MaxWidth = 286;
            SizeToContent = SizeToContent.WidthAndHeight;
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;

            var root = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            _card = new Border
            {
                Padding = new Thickness(12, 8, 10, 8),
                CornerRadius = new CornerRadius(11),
                Background = UiPalette.CardBg,
                BorderBrush = UiPalette.PillBorderTeal,
                BorderThickness = new Thickness(1.2),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var contentStack = new StackPanel { Orientation = Orientation.Vertical };
            var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

            _dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = UiPalette.Teal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            };
            Grid.SetColumn(_dot, 0);
            topGrid.Children.Add(_dot);

            _headline = new TextBlock
            {
                FontFamily = UiPalette.UiFont,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                Foreground = UiPalette.BrightText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 205,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_headline, 1);
            topGrid.Children.Add(_headline);

            _copyLabel = new TextBlock
            {
                Text = "复制",
                FontFamily = UiPalette.UiFont,
                FontSize = 9.5,
                Foreground = UiPalette.BrightText
            };
            _copyBtn = new Border
            {
                Background = UiPalette.CopyBtnBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
                Child = _copyLabel
            };
            _copyBtn.PointerReleased += (s, e) =>
            {
                e.Handled = true;
                if (!string.IsNullOrEmpty(_copyPayload))
                {
                    _copyLabel.Text = "已复制";
                    CopyPayloadRequested?.Invoke(_copyPayload);
                }
            };
            Grid.SetColumn(_copyBtn, 2);
            topGrid.Children.Add(_copyBtn);

            _closeBtn = new TextBlock
            {
                Text = "×",
                FontFamily = UiPalette.SansFont,
                FontWeight = FontWeight.Bold,
                FontSize = 14,
                Foreground = UiPalette.MutedText,
                Margin = new Thickness(6, -2, 0, 0),
                Padding = new Thickness(3, 0, 3, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            _closeBtn.PointerReleased += (s, e) =>
            {
                e.Handled = true;
                _isPinned = false;
                _autoHideTimer.Stop();
                Hide();
                PinnedDismissed?.Invoke();
            };
            Grid.SetColumn(_closeBtn, 3);
            topGrid.Children.Add(_closeBtn);

            contentStack.Children.Add(topGrid);

            _subline = new TextBlock
            {
                FontFamily = UiPalette.UiFont,
                FontSize = 10.5,
                Foreground = UiPalette.ActionMainText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 248,
                Margin = new Thickness(14, 2, 0, 0),
                IsVisible = false
            };
            contentStack.Children.Add(_subline);

            _card.Child = contentStack;
            root.Children.Add(_card);

            var tail = new Polygon
            {
                Points = new Points { new Point(0, 0), new Point(10, 0), new Point(5, 6) },
                Fill = UiPalette.CardBg,
                Stroke = UiPalette.PillBorderTeal,
                StrokeThickness = 0.8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            };
            root.Children.Add(tail);

            Content = root;

            PointerReleased += (_, e) =>
            {
                if (e.Handled) return;
                string wt = _targetWorktreeId;
                if (!_isPinned) Hide();
                ToastClicked?.Invoke(wt);
            };

            _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
            _autoHideTimer.Tick += (_, _) =>
            {
                _autoHideTimer.Stop();
                if (!_isPinned) Hide();
            };
        }

        public void ShowToast(PetWindow petWindow, ToastNotification n, bool privacyMode)
        {
            if (petWindow == null || !petWindow.IsVisible || n == null) return;
            if (_isPinned && IsVisible) return;

            _isPinned = false;
            _targetWorktreeId = n.WorktreeId;
            _closeBtn.IsVisible = false;
            _copyBtn.IsVisible = false;
            _copyLabel.Text = "复制";
            _copyPayload = null;

            string type = (n.EventType ?? "started").Trim().ToLowerInvariant();
            string ws = string.IsNullOrWhiteSpace(n.WorkspaceName) ? "Orca" : n.WorkspaceName.Trim();
            string ag = string.IsNullOrWhiteSpace(n.AgentLabel) ? "agent" : n.AgentLabel.Trim();
            string tool = string.IsNullOrWhiteSpace(n.ToolName) ? "" : n.ToolName.Trim();
            string cleanDetail = TextCleaner.Clean(n.Detail, 58);

            IBrush accent;
            if (type == "summary")
            {
                accent = UiPalette.Teal;
                _headline.Text = "勿扰期间汇总";
            }
            else if (type == "stuck")
            {
                accent = UiPalette.Amber;
                _headline.Text = privacyMode ? "有任务疑似卡住" : $"疑似卡住：{ws} / {ag}";
            }
            else if (type == "permission")
            {
                accent = UiPalette.Amber;
                _headline.Text = privacyMode ? "有任务等待授权" : $"需要授权：{ws} / {ag}";
            }
            else if (type == "error")
            {
                accent = UiPalette.Coral;
                _headline.Text = privacyMode ? "有任务执行报错" : $"需要留意：{ws} / {ag}";
                if (!privacyMode)
                {
                    _copyPayload = $"[{ws}/{ag}] {(string.IsNullOrEmpty(cleanDetail) ? "执行出错" : cleanDetail)}";
                    _copyBtn.IsVisible = true;
                }
            }
            else if (type == "finished")
            {
                accent = UiPalette.Emerald;
                _headline.Text = privacyMode ? "1 个任务已完成" : $"干完啦：{ws} / {ag}";
            }
            else if (type == "progress")
            {
                accent = UiPalette.Sky;
                _headline.Text = privacyMode
                    ? "任务进展更新"
                    : (!string.IsNullOrEmpty(tool) ? $"{ws} · 正在 {tool}" : $"{ws} / {ag} 进展");
            }
            else
            {
                accent = UiPalette.Teal;
                _headline.Text = privacyMode ? "开始干活 · 新任务" : $"开始干活：{ws} / {ag}";
            }

            _dot.Fill = accent;
            _card.BorderBrush = accent;

            string sub = (privacyMode && type != "summary") ? "" : cleanDetail;
            _subline.Text = sub;
            _subline.IsVisible = !string.IsNullOrWhiteSpace(sub);

            ShowAtPet(petWindow);
            _autoHideTimer.Stop();
            _autoHideTimer.Start();
        }

        public void ShowPinnedNeedsYou(PetWindow petWindow, int count, string summary, bool privacyMode, string targetWorktreeId = null, bool isPermission = false)
        {
            if (petWindow == null || !petWindow.IsVisible || count <= 0) return;

            _isPinned = true;
            _targetWorktreeId = targetWorktreeId;
            _autoHideTimer.Stop();
            _copyBtn.IsVisible = false;
            _closeBtn.IsVisible = true;

            _dot.Fill = UiPalette.Amber;
            _card.BorderBrush = UiPalette.Amber;
            _headline.Text = isPermission
                ? (count > 1 ? $"有 {count} 项等待授权/确认" : "等待人工授权/确认")
                : $"有 {count} 条待办需要您处理";

            string cleanSub = privacyMode ? "点击切到 Orca 查看（隐私模式）" : TextCleaner.Clean(summary, 54);
            _subline.Text = string.IsNullOrWhiteSpace(cleanSub) ? "点击切到 Orca 查看" : cleanSub;
            _subline.IsVisible = true;

            ShowAtPet(petWindow);
        }

        public void ClearPinned()
        {
            if (_isPinned)
            {
                _isPinned = false;
                Hide();
            }
        }

        private void ShowAtPet(PetWindow petWindow)
        {
            if (!IsVisible) Show();
            UpdateLayout();
            PositionAbovePet(petWindow);
        }

        private void PositionAbovePet(PetWindow petWindow)
        {
            PixelRect area = petWindow.GetCurrentWorkArea();
            double scale = petWindow.RenderScaling > 0 ? petWindow.RenderScaling : 1.0;

            int petW = (int)Math.Round(petWindow.Width * scale);
            int petH = (int)Math.Round(petWindow.Height * scale);
            int w = (int)Math.Round((Bounds.Width > 0 ? Bounds.Width : 230) * scale);
            int h = (int)Math.Round((Bounds.Height > 0 ? Bounds.Height : 52) * scale);
            int pad = (int)Math.Round(8 * scale);

            int targetX = petWindow.Position.X + (petW - w) / 2;
            targetX = Math.Clamp(targetX, area.X + pad, Math.Max(area.X + pad, area.Right - w - pad));

            int targetY = petWindow.Position.Y - h + (int)Math.Round(6 * scale);
            if (targetY < area.Y + pad)
                targetY = petWindow.Position.Y + petH + (int)Math.Round(2 * scale);

            Position = new PixelPoint(targetX, targetY);
        }
    }
}
