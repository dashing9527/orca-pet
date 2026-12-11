using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace OrcaPet.Avalonia
{
    /// <summary>
    /// Shared static immutable Avalonia brushes, pens and fonts to avoid per-frame allocations.
    /// </summary>
    public static class UiPalette
    {
        public static readonly FontFamily UiFont = new FontFamily("Microsoft YaHei UI, Segoe UI, PingFang SC, Noto Sans CJK SC, sans-serif");
        public static readonly FontFamily SansFont = new FontFamily("Segoe UI, Microsoft YaHei UI, sans-serif");
        public static readonly FontFamily MonoFont = new FontFamily("Consolas, Cascadia Mono, monospace");

        public static readonly IBrush Teal = new ImmutableSolidColorBrush(Color.FromRgb(45, 212, 191));
        public static readonly IBrush Sky = new ImmutableSolidColorBrush(Color.FromRgb(56, 189, 248));
        public static readonly IBrush Amber = new ImmutableSolidColorBrush(Color.FromRgb(245, 158, 11));
        public static readonly IBrush YellowSoft = new ImmutableSolidColorBrush(Color.FromRgb(253, 224, 71));
        public static readonly IBrush Coral = new ImmutableSolidColorBrush(Color.FromRgb(251, 113, 133));
        public static readonly IBrush Violet = new ImmutableSolidColorBrush(Color.FromRgb(167, 139, 250));
        public static readonly IBrush Emerald = new ImmutableSolidColorBrush(Color.FromRgb(74, 222, 128));
        public static readonly IBrush Orange = new ImmutableSolidColorBrush(Color.FromRgb(251, 146, 60));

        public static readonly IBrush DarkInk = new ImmutableSolidColorBrush(Color.FromRgb(15, 23, 42));
        public static readonly IBrush LightText = new ImmutableSolidColorBrush(Color.FromRgb(226, 232, 240));
        public static readonly IBrush BrightText = new ImmutableSolidColorBrush(Color.FromRgb(248, 250, 252));
        public static readonly IBrush MutedText = new ImmutableSolidColorBrush(Color.FromRgb(148, 163, 184));
        public static readonly IBrush SubtleText = new ImmutableSolidColorBrush(Color.FromRgb(100, 116, 139));
        public static readonly IBrush ActionMainText = new ImmutableSolidColorBrush(Color.FromRgb(203, 213, 225));
        public static readonly IBrush ActionSubText = new ImmutableSolidColorBrush(Color.FromRgb(125, 140, 160));

        public static readonly IBrush CardBg = new ImmutableSolidColorBrush(Color.FromArgb(244, 18, 25, 38));
        public static readonly IBrush CardBorder = new ImmutableSolidColorBrush(Color.FromArgb(88, 148, 163, 184));
        public static readonly IBrush DividerBg = new ImmutableSolidColorBrush(Color.FromArgb(35, 148, 163, 184));

        public static readonly IBrush RowBg = new ImmutableSolidColorBrush(Color.FromArgb(26, 255, 255, 255));
        public static readonly IBrush RowHoverBg = new ImmutableSolidColorBrush(Color.FromArgb(52, 45, 212, 191));
        public static readonly IBrush MsgRowBg = new ImmutableSolidColorBrush(Color.FromArgb(20, 255, 255, 255));
        public static readonly IBrush MsgRowHoverBg = new ImmutableSolidColorBrush(Color.FromArgb(42, 148, 163, 184));

        public static readonly IBrush FailRowBg = new ImmutableSolidColorBrush(Color.FromArgb(36, 251, 113, 133));
        public static readonly IBrush FailRowHoverBg = new ImmutableSolidColorBrush(Color.FromArgb(62, 251, 113, 133));
        public static readonly IBrush FailRowBorder = new ImmutableSolidColorBrush(Color.FromArgb(120, 251, 113, 133));
        public static readonly IBrush FailTitleText = new ImmutableSolidColorBrush(Color.FromRgb(254, 205, 211));
        public static readonly IBrush FailSubText = new ImmutableSolidColorBrush(Color.FromRgb(253, 164, 175));

        public static readonly IBrush PillBg = new ImmutableSolidColorBrush(Color.FromArgb(216, 16, 23, 36));
        public static readonly IBrush PillBgDeep = new ImmutableSolidColorBrush(Color.FromArgb(228, 16, 23, 36));
        public static readonly IBrush PillBorderTeal = new ImmutableSolidColorBrush(Color.FromArgb(95, 45, 212, 191));
        public static readonly IBrush PillBorderAmber = new ImmutableSolidColorBrush(Color.FromArgb(110, 245, 158, 11));
        public static readonly IBrush PillBorderSlate = new ImmutableSolidColorBrush(Color.FromArgb(72, 148, 163, 184));
        public static readonly IBrush HitTestAlpha = new ImmutableSolidColorBrush(Color.FromArgb(1, 0, 0, 0));

        public static readonly IBrush RemoteTagBg = new ImmutableSolidColorBrush(Color.FromArgb(40, 167, 139, 250));
        public static readonly IBrush RemoteTagText = new ImmutableSolidColorBrush(Color.FromRgb(196, 181, 253));
        public static readonly IBrush StuckTagBg = new ImmutableSolidColorBrush(Color.FromArgb(48, 245, 158, 11));
        public static readonly IBrush AgentBadgeBg = new ImmutableSolidColorBrush(Color.FromArgb(44, 45, 212, 191));
        public static readonly IBrush AgentBadgeText = new ImmutableSolidColorBrush(Color.FromRgb(94, 234, 212));
        public static readonly IBrush CopyBtnBg = new ImmutableSolidColorBrush(Color.FromArgb(42, 255, 255, 255));
    }
}
