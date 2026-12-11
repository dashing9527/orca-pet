using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Media.Imaging;
using OrcaPet.Core;

namespace OrcaPet.Avalonia
{
    /// <summary>
    /// Cross-platform Avalonia TrayIcon with dynamically rendered 32x32 badge icon (no WinForms/GDI dependency).
    /// </summary>
    public sealed class TrayIconHelper : IDisposable
    {
        private readonly TrayIcon _trayIcon;
        private readonly SkinManager _skinManager;
        private readonly NativeMenuItem _miToggleVisible;
        private readonly NativeMenuItem _miSkinRoot;
        private readonly NativeMenuItem _miAutoSwitch;
        private readonly NativeMenuItem _miPrivacyMode;
        private readonly NativeMenuItem _miManualDnd;
        private readonly NativeMenuItem _miStartToast;
        private readonly NativeMenuItem _miProgressToast;
        private readonly NativeMenuItem _miFinishToast;

        private int _lastBadgeCount = -999;
        private bool _lastConnected = true;
        private readonly Dictionary<(int BadgeBucket, bool Connected), WindowIcon> _iconCache = new Dictionary<(int, bool), WindowIcon>();

        public event Action TogglePetRequested;
        public event Action FocusOrcaRequested;
        public event Action RefreshRequested;
        public event Action ResetPositionRequested;
        public event Action<string> SkinChangeRequested;
        public event Action<bool> AutoSwitchToggled;
        public event Action<bool> PrivacyModeToggled;
        public event Action<bool> ManualDndToggled;
        public event Action ReloadSkinsRequested;
        public event Action<bool> StartToastToggled;
        public event Action<bool> ProgressToastToggled;
        public event Action<bool> FinishToastToggled;
        public event Action ExitRequested;

        public TrayIconHelper(AppSettings settings, SkinManager skinManager)
        {
            _skinManager = skinManager;

            var menu = new NativeMenu();

            var miFocus = new NativeMenuItem("聚焦 Orca 窗口");
            miFocus.Click += (_, _) => FocusOrcaRequested?.Invoke();
            menu.Add(miFocus);

            _miToggleVisible = new NativeMenuItem("隐藏宠物");
            _miToggleVisible.Click += (_, _) => TogglePetRequested?.Invoke();
            menu.Add(_miToggleVisible);

            var miRefresh = new NativeMenuItem("立即刷新");
            miRefresh.Click += (_, _) => RefreshRequested?.Invoke();
            menu.Add(miRefresh);

            menu.Add(new NativeMenuItemSeparator());

            _miSkinRoot = new NativeMenuItem("切换形象") { Menu = new NativeMenu() };
            RebuildSkinMenu(settings.SkinId);
            menu.Add(_miSkinRoot);

            _miAutoSwitch = new NativeMenuItem("按干活对象自动换肤") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = settings.AutoSwitch };
            _miAutoSwitch.Click += (_, _) => AutoSwitchToggled?.Invoke(_miAutoSwitch.IsChecked);
            menu.Add(_miAutoSwitch);

            _miPrivacyMode = new NativeMenuItem("隐私 / 演示模式（打码）") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = settings.PrivacyMode };
            _miPrivacyMode.Click += (_, _) => PrivacyModeToggled?.Invoke(_miPrivacyMode.IsChecked);
            menu.Add(_miPrivacyMode);

            _miManualDnd = new NativeMenuItem("勿扰模式（暂停冒泡）") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = settings.ManualDnd };
            _miManualDnd.Click += (_, _) => ManualDndToggled?.Invoke(_miManualDnd.IsChecked);
            menu.Add(_miManualDnd);

            var toastMenu = new NativeMenu();
            _miStartToast = new NativeMenuItem("新任务开始时冒泡") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = settings.ShowStartToast };
            _miStartToast.Click += (_, _) => StartToastToggled?.Invoke(_miStartToast.IsChecked);
            _miProgressToast = new NativeMenuItem("中途工具进展冒泡") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = settings.ShowProgressToast };
            _miProgressToast.Click += (_, _) => ProgressToastToggled?.Invoke(_miProgressToast.IsChecked);
            _miFinishToast = new NativeMenuItem("任务结束/报错提示") { ToggleType = NativeMenuItemToggleType.CheckBox, IsChecked = settings.ShowFinishToast };
            _miFinishToast.Click += (_, _) => FinishToastToggled?.Invoke(_miFinishToast.IsChecked);
            toastMenu.Add(_miStartToast);
            toastMenu.Add(_miProgressToast);
            toastMenu.Add(_miFinishToast);
            menu.Add(new NativeMenuItem("自动冒泡提醒") { Menu = toastMenu });

            var miReset = new NativeMenuItem("重置到右下角");
            miReset.Click += (_, _) => ResetPositionRequested?.Invoke();
            menu.Add(miReset);

            menu.Add(new NativeMenuItemSeparator());

            var miExit = new NativeMenuItem("退出");
            miExit.Click += (_, _) => ExitRequested?.Invoke();
            menu.Add(miExit);

            _trayIcon = new TrayIcon
            {
                ToolTipText = "Orca Pet · 启动中...",
                Menu = menu,
                IsVisible = true
            };
            _trayIcon.Clicked += (_, _) => TogglePetRequested?.Invoke();

            UpdateStatus(0, true);
        }

        public void SetPetVisibleState(bool visible)
        {
            _miToggleVisible.Header = visible ? "隐藏宠物" : "显示宠物";
        }

        public void RebuildSkinMenu(string selectedSkinId)
        {
            var sub = _miSkinRoot.Menu;
            sub.Items.Clear();
            for (int i = 0; i < _skinManager.Skins.Count; i++)
            {
                SkinDefinition skin = _skinManager.Skins[i];
                string skinId = skin.Id;
                string label = skin.ForTargets.Count > 0 ? $"{skin.DisplayName}  [{skin.ForTargets[0]}]" : skin.DisplayName;
                var item = new NativeMenuItem(label)
                {
                    ToggleType = NativeMenuItemToggleType.Radio,
                    IsChecked = string.Equals(skinId, selectedSkinId, StringComparison.OrdinalIgnoreCase)
                };
                item.Click += (_, _) => SkinChangeRequested?.Invoke(skinId);
                sub.Add(item);
            }
            sub.Add(new NativeMenuItemSeparator());
            var miReload = new NativeMenuItem("重新扫描 bin\\skins\\");
            miReload.Click += (_, _) => ReloadSkinsRequested?.Invoke();
            sub.Add(miReload);
        }

        public void SyncChecks(AppSettings s)
        {
            _miAutoSwitch.IsChecked = s.AutoSwitch;
            _miPrivacyMode.IsChecked = s.PrivacyMode;
            _miManualDnd.IsChecked = s.ManualDnd;
            _miStartToast.IsChecked = s.ShowStartToast;
            _miProgressToast.IsChecked = s.ShowProgressToast;
            _miFinishToast.IsChecked = s.ShowFinishToast;
            RebuildSkinMenu(s.SkinId);
        }

        public void UpdateStatus(int runningCount, bool connected)
        {
            string tip = !connected
                ? "Orca Pet · 未检测到 Orca"
                : (runningCount > 0 ? $"Orca Pet · {runningCount} 个任务运行中" : "Orca Pet · 空闲打盹中");
            if (tip.Length > 63) tip = tip.Substring(0, 63);
            _trayIcon.ToolTipText = tip;

            if (runningCount == _lastBadgeCount && connected == _lastConnected)
                return;

            _lastBadgeCount = runningCount;
            _lastConnected = connected;

            try
            {
                int bucket = runningCount > 9 ? 10 : Math.Max(0, runningCount);
                var cacheKey = (bucket, connected);
                if (!_iconCache.TryGetValue(cacheKey, out WindowIcon icon))
                {
                    icon = RenderTrayWindowIcon(runningCount, connected);
                    _iconCache[cacheKey] = icon;
                }
                _trayIcon.Icon = icon;
            }
            catch { }
        }

        private static WindowIcon RenderTrayWindowIcon(int count, bool connected)
        {
            using var rtb = new RenderTargetBitmap(new PixelSize(32, 32), new Vector(96, 96));
            using (var ctx = rtb.CreateDrawingContext())
            {
                IBrush bg = new ImmutableSolidColorBrush(count > 0 ? Color.FromRgb(20, 32, 52) : Color.FromRgb(36, 46, 62));
                IBrush ring = !connected ? UiPalette.Amber : (count > 0 ? UiPalette.Teal : UiPalette.SubtleText);
                ctx.DrawEllipse(bg, new Pen(ring, 2.4), new Point(16, 16), 13.2, 13.2);

                if (count > 0)
                {
                    string label = count > 9 ? "9+" : count.ToString();
                    double fontSize = count > 9 ? 11.5 : 14.5;
                    var ft = new FormattedText(label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        new Typeface(UiPalette.SansFont, FontStyle.Normal, FontWeight.Bold), fontSize, UiPalette.BrightText);
                    ctx.DrawText(ft, new Point((32 - ft.Width) * 0.5, (32 - ft.Height) * 0.5));
                }
                else if (!connected)
                {
                    var ft = new FormattedText("!", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                        new Typeface(UiPalette.SansFont, FontStyle.Normal, FontWeight.Bold), 15, UiPalette.Amber);
                    ctx.DrawText(ft, new Point((32 - ft.Width) * 0.5, (32 - ft.Height) * 0.5));
                }
                else
                {
                    ctx.DrawEllipse(UiPalette.LightText, null, new Point(15.5, 20.5), 7.5, 3.5);
                    ctx.DrawEllipse(UiPalette.LightText, null, new Point(18.5, 11.5), 2.5, 1.5);
                    ctx.DrawEllipse(UiPalette.LightText, null, new Point(11.5, 13.5), 1.6, 1.6);
                }
            }

            using var ms = new MemoryStream();
            rtb.Save(ms);
            ms.Position = 0;
            return new WindowIcon(ms);
        }

        public void Dispose()
        {
            try
            {
                _trayIcon.Icon = null;
                _trayIcon.IsVisible = false;
                _trayIcon.Dispose();
                _iconCache.Clear();
            }
            catch { }
        }
    }
}
