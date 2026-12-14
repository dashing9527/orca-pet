using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using OrcaPet.Core;

namespace OrcaPet.Avalonia
{
    public class BubbleWindow : Window
    {
        private const int MaxVisibleItems = 5;

        private readonly Ellipse _statusDot;
        private readonly TextBlock _headerTitle;
        private readonly TextBlock _headerHint;
        private readonly Border _dismissAllBtn;
        private readonly StackPanel _itemsPanel;
        private readonly TextBlock _footerText;

        public event Action HoverEntered;
        public event Action HoverLeft;
        public event Action<ActiveTaskItem> ItemClicked;
        public event Action<FailedTaskItem> FailedItemClicked;
        public event Action<FailedTaskItem> FailedItemDismissed;
        public event Action DismissAllFailedClicked;
        public event Action<string> CopyErrorClicked;
        public event Action RetryClicked;

        public BubbleWindow()
        {
            Title = "Orca Pet Bubble";
            Width = 316;
            SizeToContent = SizeToContent.Height;
            SystemDecorations = SystemDecorations.None;
            TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
            Background = Brushes.Transparent;
            Topmost = true;
            ShowInTaskbar = false;
            ShowActivated = false;
            CanResize = false;

            var outer = new Border
            {
                Margin = new Thickness(4),
                Padding = new Thickness(14, 12, 14, 12),
                CornerRadius = new CornerRadius(12),
                Background = UiPalette.CardBg,
                BorderBrush = UiPalette.CardBorder,
                BorderThickness = new Thickness(1.1)
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };

            var headerGrid = new Grid
            {
                Margin = new Thickness(0, 0, 0, 8),
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto")
            };

            _statusDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = UiPalette.MutedText,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            Grid.SetColumn(_statusDot, 0);
            headerGrid.Children.Add(_statusDot);

            _headerTitle = new TextBlock
            {
                Text = "Orca 状态读取中...",
                FontFamily = UiPalette.UiFont,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12.5,
                Foreground = UiPalette.BrightText,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_headerTitle, 1);
            headerGrid.Children.Add(_headerTitle);

            _headerHint = new TextBlock
            {
                Text = "点击聚焦",
                FontFamily = UiPalette.UiFont,
                FontSize = 10.5,
                Foreground = UiPalette.MutedText,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_headerHint, 2);
            headerGrid.Children.Add(_headerHint);

            _dismissAllBtn = new Border
            {
                Background = UiPalette.CopyBtnBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1.5, 6, 1.5),
                Cursor = new Cursor(StandardCursorType.Hand),
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false,
                Child = new TextBlock
                {
                    Text = "全部已看",
                    FontFamily = UiPalette.UiFont,
                    FontSize = 10,
                    Foreground = UiPalette.BrightText
                }
            };
            _dismissAllBtn.PointerReleased += (_, e) =>
            {
                e.Handled = true;
                DismissAllFailedClicked?.Invoke();
            };
            Grid.SetColumn(_dismissAllBtn, 2);
            headerGrid.Children.Add(_dismissAllBtn);

            stack.Children.Add(headerGrid);

            stack.Children.Add(new Border
            {
                Height = 1,
                Background = UiPalette.DividerBg,
                Margin = new Thickness(0, 0, 0, 8)
            });

            _itemsPanel = new StackPanel { Orientation = Orientation.Vertical };
            stack.Children.Add(_itemsPanel);

            _footerText = new TextBlock
            {
                FontFamily = UiPalette.UiFont,
                FontSize = 10.5,
                Foreground = UiPalette.SubtleText,
                Margin = new Thickness(0, 8, 0, 0),
                Text = ""
            };
            stack.Children.Add(_footerText);

            outer.Child = stack;
            Content = outer;

            PointerEntered += (_, _) => HoverEntered?.Invoke();
            PointerExited += (_, _) => HoverLeft?.Invoke();
        }

        public void UpdateSnapshot(PollSnapshot snapshot, AppSettings settings, IReadOnlyList<FailedTaskItem> visibleFailedItems = null)
        {
            _itemsPanel.Children.Clear();
            _dismissAllBtn.IsVisible = false;
            _headerHint.IsVisible = true;
            bool privacy = settings != null && settings.PrivacyMode;
            int stuckMin = settings != null ? settings.StuckMinutes : 10;

            if (snapshot == null)
            {
                _statusDot.Fill = UiPalette.MutedText;
                _headerTitle.Text = "正在连接 Orca...";
                _headerHint.Text = "";
                _footerText.Text = "";
                return;
            }

            if (!snapshot.Connected)
            {
                _statusDot.Fill = UiPalette.Amber;
                _headerTitle.Text = "未检测到 Orca";
                _headerHint.Text = "点击重试";

                _itemsPanel.Children.Add(CreateClickableMessageRow(
                    string.IsNullOrWhiteSpace(snapshot.ErrorMessage) ? "请确认 Orca 正在运行" : snapshot.ErrorMessage,
                    () => RetryClicked?.Invoke()));
                _footerText.Text = "上次检查 " + snapshot.PolledAt.ToString("HH:mm:ss");
                return;
            }

            string modeLabel = snapshot.FromPlugin ? "事件驱动" : "兜底轮询";
            if (privacy) modeLabel += " · 隐私打码";
            if (snapshot.RemoteOffline != null && snapshot.RemoteOffline.Count > 0)
                modeLabel += " · 远程离线(" + string.Join(",", snapshot.RemoteOffline) + ")";

            int count = snapshot.RunningCount;
            IReadOnlyList<FailedTaskItem> failedList = visibleFailedItems ?? (IReadOnlyList<FailedTaskItem>)snapshot.FailedItems;
            int failCount = failedList != null ? failedList.Count : 0;

            if (failCount > 0)
            {
                for (int f = 0; f < Math.Min(2, failCount); f++)
                    _itemsPanel.Children.Add(CreateFailedRow(failedList[f], privacy));
            }

            if (count == 0)
            {
                _statusDot.Fill = failCount > 0 ? UiPalette.Coral : UiPalette.MutedText;
                _headerTitle.Text = failCount > 0 ? $"Orca 空闲 · {failCount} 条失败待看" : "Orca 空闲 · 打盹中";
                if (failCount > 0)
                {
                    _headerHint.IsVisible = false;
                    _dismissAllBtn.IsVisible = true;
                }
                else
                {
                    _headerHint.Text = "双击聚焦";
                }

                if (failCount == 0)
                {
                    _itemsPanel.Children.Add(CreateClickableMessageRow(
                        "当前没有正在运行的任务，点此切到 Orca",
                        () => ItemClicked?.Invoke(null)));
                }
                _footerText.Text = $"{modeLabel} · 共 {snapshot.TotalWorktrees} 个工作区 · {snapshot.PolledAt:HH:mm:ss}";
                return;
            }

            _statusDot.Fill = UiPalette.Teal;
            _headerTitle.Text = $"Orca 运行中 · {count} 个任务";
            if (failCount > 0)
            {
                _headerHint.IsVisible = false;
                _dismissAllBtn.IsVisible = true;
            }
            else
            {
                _headerHint.Text = "点任意项跳转";
            }

            List<ActiveTaskItem> items = snapshot.ActiveItems;
            int showCount = Math.Min(MaxVisibleItems, items.Count);
            for (int i = 0; i < showCount; i++)
                _itemsPanel.Children.Add(CreateTaskRow(items[i], i + 1, privacy, stuckMin));

            int remaining = items.Count - showCount;
            _footerText.Text = remaining > 0
                ? $"还有 {remaining} 个运行中… · {modeLabel} · {snapshot.PolledAt:HH:mm:ss}"
                : $"{modeLabel} · 更新于 {snapshot.PolledAt:HH:mm:ss}";
        }

        private Control CreateFailedRow(FailedTaskItem fail, bool privacy)
        {
            var rowBorder = new Border
            {
                Background = UiPalette.FailRowBg,
                BorderBrush = UiPalette.FailRowBorder,
                BorderThickness = new Thickness(0.9),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var stack = new StackPanel { Orientation = Orientation.Vertical };
            var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };

            var bang = new Border
            {
                Width = 15,
                Height = 15,
                CornerRadius = new CornerRadius(7.5),
                Background = UiPalette.Coral,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "!",
                    FontWeight = FontWeight.Bold,
                    FontSize = 10,
                    Foreground = UiPalette.DarkInk,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(bang, 0);
            topGrid.Children.Add(bang);

            string titleText = privacy
                ? "任务执行失败（隐私模式）"
                : $"{(string.IsNullOrWhiteSpace(fail.WorkspaceName) ? "Orca" : fail.WorkspaceName)} · 失败";
            var titleTb = new TextBlock
            {
                Text = titleText,
                FontFamily = UiPalette.UiFont,
                FontWeight = FontWeight.SemiBold,
                FontSize = 11.5,
                Foreground = UiPalette.FailTitleText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(titleTb, 1);
            topGrid.Children.Add(titleTb);

            if (!privacy)
            {
                var copyLabel = new TextBlock
                {
                    Text = "复制",
                    FontFamily = UiPalette.UiFont,
                    FontSize = 9.5,
                    Foreground = UiPalette.BrightText
                };
                var copyBtn = new Border
                {
                    Background = UiPalette.CopyBtnBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(5, 1, 5, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = copyLabel
                };
                copyBtn.PointerReleased += (s, e) =>
                {
                    e.Handled = true;
                    copyLabel.Text = "已复制";
                    CopyErrorClicked?.Invoke($"[{fail.WorkspaceName}] {fail.ErrorSummary}");
                };
                Grid.SetColumn(copyBtn, 2);
                topGrid.Children.Add(copyBtn);
            }

            var dismissBtn = new Border
            {
                Background = UiPalette.CopyBtnBg,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(5, 0, 0, 0),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = "已看",
                    FontFamily = UiPalette.UiFont,
                    FontSize = 9.5,
                    Foreground = UiPalette.BrightText
                }
            };
            dismissBtn.PointerReleased += (_, e) =>
            {
                e.Handled = true;
                FailedItemDismissed?.Invoke(fail);
            };
            Grid.SetColumn(dismissBtn, 3);
            topGrid.Children.Add(dismissBtn);

            stack.Children.Add(topGrid);
            stack.Children.Add(new TextBlock
            {
                Text = privacy ? "点击跳转对应会话查看详情" : TextCleaner.Clean(fail.ErrorSummary, 58),
                FontFamily = UiPalette.UiFont,
                FontSize = 10.5,
                Foreground = UiPalette.FailSubText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(21, 2, 0, 0)
            });

            rowBorder.Child = stack;
            rowBorder.PointerEntered += (_, _) => rowBorder.Background = UiPalette.FailRowHoverBg;
            rowBorder.PointerExited += (_, _) => rowBorder.Background = UiPalette.FailRowBg;
            rowBorder.PointerReleased += (_, e) => { if (!e.Handled) FailedItemClicked?.Invoke(fail); };
            return rowBorder;
        }

        private Control CreateTaskRow(ActiveTaskItem item, int index, bool privacy, int stuckMinutes)
        {
            bool isUnread = item.HasUnread;
            bool isStuck = item.IsStuck(stuckMinutes);

            var rowBorder = new Border
            {
                Background = UiPalette.RowBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 0, 0, 5),
                Cursor = new Cursor(StandardCursorType.Hand)
            };

            var rowStack = new StackPanel { Orientation = Orientation.Vertical };
            var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto") };

            var leftPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (isUnread)
            {
                leftPanel.Children.Add(new Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Fill = UiPalette.Sky,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 5, 0)
                });
            }

            string wsLabel = privacy
                ? $"运行任务 #{index}"
                : (string.IsNullOrWhiteSpace(item.WorkspaceName) ? "未命名工作区" : item.WorkspaceName);

            leftPanel.Children.Add(new TextBlock
            {
                Text = wsLabel,
                FontFamily = UiPalette.UiFont,
                FontWeight = FontWeight.SemiBold,
                FontSize = 12,
                MaxWidth = 148,
                Foreground = UiPalette.BrightText,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            if (!privacy && !string.IsNullOrWhiteSpace(item.HostLabel))
            {
                leftPanel.Children.Add(new Border
                {
                    Background = UiPalette.RemoteTagBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "远程·" + item.HostLabel,
                        FontFamily = UiPalette.UiFont,
                        FontSize = 9,
                        Foreground = UiPalette.RemoteTagText
                    }
                });
            }

            if (isStuck)
            {
                leftPanel.Children.Add(new Border
                {
                    Background = UiPalette.StuckTagBg,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 1, 4, 1),
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = "疑似卡住",
                        FontFamily = UiPalette.UiFont,
                        FontSize = 9,
                        Foreground = UiPalette.YellowSoft
                    }
                });
            }

            Grid.SetColumn(leftPanel, 0);
            topGrid.Children.Add(leftPanel);

            string elapsed = item.ElapsedLabel;
            if (!string.IsNullOrEmpty(elapsed))
            {
                var elapsedTb = new TextBlock
                {
                    Text = elapsed,
                    FontFamily = UiPalette.UiFont,
                    FontSize = 10,
                    Foreground = UiPalette.MutedText,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 0, 0)
                };
                Grid.SetColumn(elapsedTb, 1);
                topGrid.Children.Add(elapsedTb);
            }

            var badge = new Border
            {
                Background = UiPalette.AgentBadgeBg,
                BorderBrush = UiPalette.PillBorderTeal,
                BorderThickness = new Thickness(0.8),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = item.ShortAgentLabel,
                    FontFamily = UiPalette.MonoFont,
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = UiPalette.AgentBadgeText
                }
            };
            Grid.SetColumn(badge, 2);
            topGrid.Children.Add(badge);

            rowStack.Children.Add(topGrid);

            if (privacy)
            {
                rowStack.Children.Add(new TextBlock
                {
                    Text = isUnread ? "有未读更新 · 工作中（隐私模式）" : "工作中（隐私模式）",
                    FontFamily = UiPalette.UiFont,
                    FontSize = 10.5,
                    Foreground = UiPalette.MutedText,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
            else if (item.RecentActions != null && item.RecentActions.Count > 0)
            {
                int limit = Math.Min(3, item.RecentActions.Count);
                for (int r = 0; r < limit; r++)
                {
                    bool isLatest = (r == 0);
                    string cleaned = TextCleaner.Clean(item.RecentActions[r], 56);
                    if (string.IsNullOrEmpty(cleaned)) continue;
                    rowStack.Children.Add(new TextBlock
                    {
                        Text = isLatest ? cleaned : ("· " + cleaned),
                        FontFamily = UiPalette.UiFont,
                        FontSize = isLatest ? 11 : 10,
                        Foreground = isLatest ? UiPalette.ActionMainText : UiPalette.ActionSubText,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(isLatest ? 0 : 4, isLatest ? 3 : 1.5, 0, 0)
                    });
                }
            }
            else
            {
                rowStack.Children.Add(new TextBlock
                {
                    Text = item.DisplaySubtitle,
                    FontFamily = UiPalette.UiFont,
                    FontSize = 11,
                    Foreground = UiPalette.ActionMainText,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }

            rowBorder.Child = rowStack;
            rowBorder.PointerEntered += (_, _) => rowBorder.Background = UiPalette.RowHoverBg;
            rowBorder.PointerExited += (_, _) => rowBorder.Background = UiPalette.RowBg;
            rowBorder.PointerReleased += (_, _) => ItemClicked?.Invoke(item);
            return rowBorder;
        }

        private Control CreateClickableMessageRow(string message, Action onClick)
        {
            var border = new Border
            {
                Background = UiPalette.MsgRowBg,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 9, 10, 9),
                Cursor = new Cursor(StandardCursorType.Hand),
                Child = new TextBlock
                {
                    Text = message,
                    FontFamily = UiPalette.UiFont,
                    FontSize = 11.5,
                    Foreground = UiPalette.ActionMainText,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            border.PointerEntered += (_, _) => border.Background = UiPalette.MsgRowHoverBg;
            border.PointerExited += (_, _) => border.Background = UiPalette.MsgRowBg;
            border.PointerReleased += (_, _) => onClick?.Invoke();
            return border;
        }

        public void PositionNearPet(PetWindow petWindow)
        {
            if (petWindow == null) return;
            UpdateLayout();

            PixelRect area = petWindow.GetCurrentWorkArea();
            double scale = petWindow.RenderScaling > 0 ? petWindow.RenderScaling : 1.0;

            int petW = (int)Math.Round(petWindow.Width * scale);
            int petH = (int)Math.Round(petWindow.Height * scale);
            int bw = (int)Math.Round((Bounds.Width > 0 ? Bounds.Width : Width) * scale);
            int bh = (int)Math.Round((Bounds.Height > 0 ? Bounds.Height : 140) * scale);
            int pad = (int)Math.Round(8 * scale);

            int targetX = petWindow.Position.X + (petW - bw) / 2;
            targetX = Math.Clamp(targetX, area.X + pad, Math.Max(area.X + pad, area.Right - bw - pad));

            int targetY = petWindow.Position.Y - bh + (int)Math.Round(4 * scale);
            if (targetY < area.Y + pad)
                targetY = petWindow.Position.Y + petH - (int)Math.Round(4 * scale);

            Position = new PixelPoint(targetX, targetY);
        }
    }
}
