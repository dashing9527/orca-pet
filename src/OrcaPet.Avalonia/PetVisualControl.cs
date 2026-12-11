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
    public sealed class LoadedAvaloniaSkinFrames : IDisposable
    {
        public List<Bitmap> Idle { get; } = new List<Bitmap>();
        public List<Bitmap> Busy { get; } = new List<Bitmap>();
        public List<Bitmap> Sleep { get; } = new List<Bitmap>();
        public List<Bitmap> Blink { get; } = new List<Bitmap>();

        public bool HasAnyValidFrame => Idle.Count > 0 || Busy.Count > 0 || Sleep.Count > 0;

        public static LoadedAvaloniaSkinFrames Load(ResolvedSkinFramePaths paths)
        {
            var frames = new LoadedAvaloniaSkinFrames();
            if (paths == null || !paths.HasAnyValidFrame) return frames;
            int w = paths.DecodePixelWidth;
            LoadList(paths.Idle, frames.Idle, w);
            LoadList(paths.Busy, frames.Busy, w);
            LoadList(paths.Sleep, frames.Sleep, w);
            LoadList(paths.Blink, frames.Blink, w);
            return frames;
        }

        private static void LoadList(List<string> src, List<Bitmap> dst, int decodeWidth)
        {
            for (int i = 0; i < src.Count; i++)
            {
                try
                {
                    using var fs = File.OpenRead(src[i]);
                    var bmp = Bitmap.DecodeToWidth(fs, decodeWidth, BitmapInterpolationMode.MediumQuality);
                    dst.Add(bmp);
                }
                catch { }
            }
        }

        public void Dispose()
        {
            DisposeList(Idle);
            DisposeList(Busy);
            DisposeList(Sleep);
            DisposeList(Blink);
        }

        private static void DisposeList(List<Bitmap> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                try { list[i]?.Dispose(); } catch { }
            }
            list.Clear();
        }
    }

    /// <summary>
    /// Ultra-lightweight custom Avalonia control rendering all 3 built-in vector pets (Orca, Mikan, Wisp),
    /// external PNG frame skins, and expression overlays directly via DrawingContext (zero visual-tree churn).
    /// </summary>
    public class PetVisualControl : Control, IDisposable
    {
        // Cached immutable paints for vector skins
        private static readonly IBrush ShadowBrush = new ImmutableSolidColorBrush(Color.FromArgb(72, 10, 16, 28));

        // Orca paints
        private static readonly IBrush OrcaDark = new ImmutableSolidColorBrush(Color.FromRgb(22, 31, 46));
        private static readonly IBrush OrcaBack = new ImmutableSolidColorBrush(Color.FromRgb(30, 41, 59));
        private static readonly IBrush OrcaBelly = new ImmutableSolidColorBrush(Color.FromRgb(241, 245, 249));
        private static readonly IBrush OrcaBlush = new ImmutableSolidColorBrush(Color.FromArgb(130, 251, 113, 133));
        private static readonly Pen OrcaOutline = new Pen(new ImmutableSolidColorBrush(Color.FromRgb(12, 18, 30)), 1.4);

        // Mikan (Cat) paints
        private static readonly IBrush CatOrange = new ImmutableSolidColorBrush(Color.FromRgb(245, 158, 66));
        private static readonly IBrush CatStripe = new ImmutableSolidColorBrush(Color.FromRgb(194, 98, 28));
        private static readonly IBrush CatBelly = new ImmutableSolidColorBrush(Color.FromRgb(255, 244, 228));
        private static readonly IBrush CatEarInner = new ImmutableSolidColorBrush(Color.FromRgb(253, 186, 174));
        private static readonly IBrush CatNose = new ImmutableSolidColorBrush(Color.FromRgb(236, 112, 130));
        private static readonly Pen CatOutline = new Pen(new ImmutableSolidColorBrush(Color.FromRgb(120, 56, 16)), 1.3);
        private static readonly Pen CatTailPen = new Pen(CatOrange, 6.5, lineCap: PenLineCap.Round);

        // Wisp paints
        private static readonly IBrush WispBody = new ImmutableSolidColorBrush(Color.FromRgb(224, 242, 254));
        private static readonly IBrush WispGlow = new ImmutableSolidColorBrush(Color.FromArgb(66, 56, 189, 248));
        private static readonly IBrush WispVisor = new ImmutableSolidColorBrush(Color.FromRgb(15, 23, 42));
        private static readonly IBrush WispCyan = new ImmutableSolidColorBrush(Color.FromRgb(45, 212, 191));
        private static readonly Pen WispOutline = new Pen(new ImmutableSolidColorBrush(Color.FromRgb(56, 189, 248)), 1.3);
        private static readonly Pen WispAntennaPen = new Pen(UiPalette.Sky, 2.0, lineCap: PenLineCap.Round);

        // Expression paints
        private static readonly IBrush EyeDark = new ImmutableSolidColorBrush(Color.FromRgb(15, 23, 42));
        private static readonly IBrush EyeWhite = new ImmutableSolidColorBrush(Color.FromRgb(255, 255, 255));
        private static readonly Pen EyeClosedPen = new Pen(new ImmutableSolidColorBrush(Color.FromRgb(15, 23, 42)), 1.8, lineCap: PenLineCap.Round);
        private static readonly Pen EyeClosedLightPen = new Pen(new ImmutableSolidColorBrush(Color.FromRgb(226, 232, 240)), 1.8, lineCap: PenLineCap.Round);
        private static readonly Pen CyanClosedPen = new Pen(WispCyan, 1.8, lineCap: PenLineCap.Round);
        private static readonly Pen QuestionOutlinePen = new Pen(UiPalette.DarkInk, 1.2);
        private static readonly Pen UnreadOutlinePen = new Pen(UiPalette.Sky, 1.0);
        private static readonly IBrush SweatBrush = new ImmutableSolidColorBrush(Color.FromRgb(56, 189, 248));

        // Cached static vector geometries (zero per-frame allocation)
        private static readonly StreamGeometry OrcaTailGeo = StreamPoly(new Point(70, 56), new Point(88, 44), new Point(84, 58), new Point(90, 68), new Point(72, 63));
        private static readonly StreamGeometry OrcaDorsalGeo = StreamPoly(new Point(42, 27), new Point(54, 12), new Point(59, 28));
        private static readonly StreamGeometry CatLeftEarGeo = StreamPoly(new Point(27, 36), new Point(24, 17), new Point(41, 27));
        private static readonly StreamGeometry CatRightEarGeo = StreamPoly(new Point(69, 36), new Point(72, 17), new Point(55, 27));
        private static readonly StreamGeometry CatLeftEarInnerGeo = StreamPoly(new Point(29, 33), new Point(27, 22), new Point(38, 28));
        private static readonly StreamGeometry CatRightEarInnerGeo = StreamPoly(new Point(67, 33), new Point(69, 22), new Point(58, 28));
        private static readonly StreamGeometry SweatDropGeo = StreamPoly(new Point(0, 0), new Point(4, 8), new Point(0, 11), new Point(-4, 8));

        private SkinDefinition _skin;
        private LoadedAvaloniaSkinFrames _externalFrames;

        private bool _isBusy;
        private bool _isConnected = true;
        private bool _isHovered;
        private bool _hasNeedsYou;
        private int _unreadOnlyCount;
        private double _celebrateRemaining;
        private double _errorShakeRemaining;

        private double _phase;
        private double _idleSeconds;
        private double _blinkTimer = 2.6;
        private double _blinkRemaining;
        private double _frameAccum;
        private int _frameIndex;
        private string _lastFrameState = "";
        private readonly Random _rng = new Random();

        // Derived per-tick animation state
        private double _bobY;
        private double _swayX;
        private double _tiltDeg;
        private double _hoverScale = 1.0;
        private double _shadowScale = 1.0;
        private double _tailAngle;
        private double _finAngle;
        private bool _isSleeping;
        private bool _isBlinking;
        private Bitmap _currentExternalBitmap;

        public SkinDefinition CurrentSkin => _skin;
        public bool IsBusy => _isBusy || _celebrateRemaining > 0 || _errorShakeRemaining > 0;
        public bool IsSleeping => !_isBusy && _celebrateRemaining <= 0 && _errorShakeRemaining <= 0 && !_hasNeedsYou && _idleSeconds >= 4.0 && !_isHovered;

        public PetVisualControl(SkinDefinition initialSkin, LoadedAvaloniaSkinFrames initialFrames)
        {
            Width = 96;
            Height = 96;
            ClipToBounds = false;
            ApplySkin(initialSkin, initialFrames);
        }

        public void ApplySkin(SkinDefinition skin, LoadedAvaloniaSkinFrames frames)
        {
            _externalFrames?.Dispose();
            _currentExternalBitmap = null;
            _skin = skin ?? new SkinDefinition { Id = "orca", DisplayName = "小虎鲸 Orca", FallbackBuiltin = BuiltinSkinKind.Orca };
            _externalFrames = (frames != null && frames.HasAnyValidFrame) ? frames : null;
            _frameAccum = 0;
            _frameIndex = 0;
            _lastFrameState = "";
            UpdateExternalSpriteFrame(0);
            InvalidateVisual();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnDetachedFromVisualTree(e);
            Dispose();
        }

        public void Dispose()
        {
            _externalFrames?.Dispose();
            _externalFrames = null;
            _currentExternalBitmap = null;
        }

        public void SetState(bool isBusy, bool isConnected)
        {
            if (isBusy && !_isBusy) _idleSeconds = 0;
            _isBusy = isBusy;
            _isConnected = isConnected;
        }

        public void SetHovered(bool hovered) => _isHovered = hovered;

        public void TriggerCelebrate(double seconds)
        {
            _celebrateRemaining = seconds;
            _idleSeconds = 0;
        }

        public void TriggerErrorShake(double seconds)
        {
            _errorShakeRemaining = seconds;
            _idleSeconds = 0;
        }

        public void SetAttention(bool hasNeedsYou, int unreadOnlyCount)
        {
            _hasNeedsYou = hasNeedsYou;
            _unreadOnlyCount = hasNeedsYou ? 0 : Math.Max(0, unreadOnlyCount);
            if (hasNeedsYou) _idleSeconds = 0;
            InvalidateVisual();
        }

        public void Tick(double dt)
        {
            if (_celebrateRemaining > 0) _celebrateRemaining = Math.Max(0, _celebrateRemaining - dt);
            if (_errorShakeRemaining > 0) _errorShakeRemaining = Math.Max(0, _errorShakeRemaining - dt);

            bool celebrating = _celebrateRemaining > 0;
            bool shakingError = _errorShakeRemaining > 0;

            _phase += dt * ((_isBusy || celebrating || shakingError) ? 6.0 : 2.1);
            if (_phase > Math.PI * 200) _phase -= Math.PI * 200;

            if (_isBusy || celebrating || shakingError || _hasNeedsYou)
                _idleSeconds = 0;
            else
                _idleSeconds += dt;

            _isSleeping = !_isBusy && !celebrating && !shakingError && !_hasNeedsYou && _idleSeconds >= 4.0 && !_isHovered;

            _isBlinking = false;
            if (!_isSleeping)
            {
                if (_blinkRemaining > 0)
                {
                    _blinkRemaining -= dt;
                    _isBlinking = true;
                }
                else
                {
                    _blinkTimer -= dt;
                    if (_blinkTimer <= 0)
                    {
                        _blinkRemaining = 0.14;
                        _blinkTimer = 2.4 + _rng.NextDouble() * 3.2;
                        _isBlinking = true;
                    }
                }
            }

            if (shakingError)
            {
                _bobY = 1.5;
                _swayX = Math.Sin(_phase * 3.4) * 3.8;
                _tiltDeg = Math.Sin(_phase * 3.4) * 6.5;
            }
            else if (celebrating)
            {
                _bobY = -Math.Abs(Math.Sin(_phase * 1.4)) * 9.5;
                _swayX = Math.Sin(_phase * 0.7) * 3.0;
                _tiltDeg = Math.Sin(_phase * 1.4) * 7.5;
            }
            else if (_isBusy)
            {
                _bobY = -Math.Abs(Math.Sin(_phase)) * 5.2;
                _swayX = Math.Sin(_phase * 0.5) * 4.5;
                _tiltDeg = Math.Sin(_phase * 0.5) * 4.2;
            }
            else if (_hasNeedsYou)
            {
                _bobY = Math.Sin(_phase) * 1.8;
                _swayX = 0;
                _tiltDeg = 7.5 + Math.Sin(_phase * 0.8) * 1.5;
            }
            else if (_isSleeping)
            {
                _bobY = Math.Sin(_phase * 0.65) * 1.4 + 2.0;
                _swayX = 0;
                _tiltDeg = -3.0 + Math.Sin(_phase * 0.65) * 1.0;
            }
            else
            {
                _bobY = Math.Sin(_phase) * 2.4;
                _swayX = Math.Sin(_phase * 0.35) * 1.5;
                _tiltDeg = Math.Sin(_phase * 0.35) * 1.6;
            }

            double targetScale = _isHovered ? 1.05 : 1.0;
            _hoverScale += (targetScale - _hoverScale) * 0.25;

            _shadowScale = Math.Clamp(1.0 + (_bobY * 0.025), 0.78, 1.08);
            _tailAngle = _isBusy ? Math.Sin(_phase * 1.7) * 15.0 : (_isSleeping ? 4.0 : Math.Sin(_phase * 0.8) * 6.0);
            _finAngle = _isBusy ? Math.Sin(_phase * 1.7 + 0.8) * 14.0 : Math.Sin(_phase * 0.8) * 4.0;

            if (_externalFrames != null)
                UpdateExternalSpriteFrame(dt);

            InvalidateVisual();
        }

        private void UpdateExternalSpriteFrame(double dt)
        {
            if (_externalFrames == null) { _currentExternalBitmap = null; return; }

            List<Bitmap> list;
            string state;
            if (_isBlinking && _externalFrames.Blink.Count > 0) { list = _externalFrames.Blink; state = "blink"; }
            else if (_isBusy && _externalFrames.Busy.Count > 0) { list = _externalFrames.Busy; state = "busy"; }
            else if (_isSleeping && _externalFrames.Sleep.Count > 0) { list = _externalFrames.Sleep; state = "sleep"; }
            else if (_externalFrames.Idle.Count > 0) { list = _externalFrames.Idle; state = "idle"; }
            else if (_externalFrames.Busy.Count > 0) { list = _externalFrames.Busy; state = "busy"; }
            else { list = _externalFrames.Sleep; state = "sleep"; }

            if (list == null || list.Count == 0) { _currentExternalBitmap = null; return; }

            if (state != _lastFrameState)
            {
                _lastFrameState = state;
                _frameIndex = 0;
                _frameAccum = 0;
            }

            if (list.Count > 1)
            {
                double fps = _skin != null && _skin.Fps > 0 ? _skin.Fps : 6;
                double frameDuration = 1.0 / (_isBusy ? Math.Max(fps, 6) : Math.Min(fps, 6));
                _frameAccum += dt;
                if (_frameAccum >= frameDuration)
                {
                    _frameAccum %= frameDuration;
                    _frameIndex = (_frameIndex + 1) % list.Count;
                }
            }

            _currentExternalBitmap = list[_frameIndex % list.Count];
        }

        public override void Render(DrawingContext ctx)
        {
            base.Render(ctx);

            // 1. Ground shadow
            using (ctx.PushTransform(Matrix.CreateTranslation(-48, -84) * Matrix.CreateScale(_shadowScale, _shadowScale) * Matrix.CreateTranslation(48, 84)))
            {
                ctx.DrawEllipse(ShadowBrush, null, new Point(48, 83.5), 26, 5.5);
            }

            // 2. Body transform
            var bodyMatrix =
                Matrix.CreateTranslation(-48, -56)
                * Matrix.CreateScale(_hoverScale, _hoverScale)
                * Matrix.CreateRotation(_tiltDeg * Math.PI / 180.0)
                * Matrix.CreateTranslation(48 + _swayX, 56 + _bobY);

            using (ctx.PushTransform(bodyMatrix))
            {
                if (_externalFrames != null && _currentExternalBitmap != null)
                {
                    double sz = _skin != null ? Math.Clamp(_skin.Size, 56, 86) : 78;
                    double off = (96 - sz) * 0.5;
                    ctx.DrawImage(_currentExternalBitmap, new Rect(off, off + 2, sz, sz));
                }
                else
                {
                    BuiltinSkinKind kind = _skin != null ? _skin.FallbackBuiltin : BuiltinSkinKind.Orca;
                    if (kind == BuiltinSkinKind.Cat) DrawMikanCat(ctx);
                    else if (kind == BuiltinSkinKind.Wisp) DrawWisp(ctx);
                    else DrawOrca(ctx);
                }
            }

            // 3. Overlays (Zzz / Busy Spark / ? / Unread / Sweat / Celebrate)
            DrawOverlays(ctx);
        }

        private void DrawOrca(DrawingContext ctx)
        {
            // Tail fin
            using (ctx.PushTransform(Matrix.CreateTranslation(-74, -60) * Matrix.CreateRotation(_tailAngle * Math.PI / 180.0) * Matrix.CreateTranslation(74, 60)))
            {
                ctx.DrawGeometry(OrcaDark, OrcaOutline, OrcaTailGeo);
            }

            // Dorsal fin
            ctx.DrawGeometry(OrcaDark, OrcaOutline, OrcaDorsalGeo);

            // Chubby rounded whale body
            ctx.DrawEllipse(OrcaBack, OrcaOutline, new Point(46, 52), 30, 24);

            // White belly patch
            ctx.DrawEllipse(OrcaBelly, null, new Point(40, 63), 21, 11);

            // Characteristic Orca white eye patch
            using (ctx.PushTransform(Matrix.CreateTranslation(-56, -42) * Matrix.CreateRotation(-16 * Math.PI / 180.0) * Matrix.CreateTranslation(56, 42)))
            {
                ctx.DrawEllipse(OrcaBelly, null, new Point(56, 42), 8.5, 4.8);
            }

            // Side flipper
            using (ctx.PushTransform(Matrix.CreateTranslation(-48, -62) * Matrix.CreateRotation(_finAngle * Math.PI / 180.0) * Matrix.CreateTranslation(48, 62)))
            {
                ctx.DrawEllipse(OrcaDark, OrcaOutline, new Point(53, 66), 9.5, 5.2);
            }

            // Cute rosy cheek
            ctx.DrawEllipse(OrcaBlush, null, new Point(25, 54), 4.2, 2.5);
            ctx.DrawEllipse(OrcaBlush, null, new Point(45, 55), 4.2, 2.5);

            // Eyes (light-colored on dark head)
            if (_isSleeping || _isBlinking)
            {
                ctx.DrawLine(EyeClosedLightPen, new Point(25, 47), new Point(31, 47));
                ctx.DrawLine(EyeClosedLightPen, new Point(39, 47), new Point(45, 47));
            }
            else if (_isBusy)
            {
                ctx.DrawEllipse(EyeWhite, null, new Point(28, 46), 3.6, 3.8);
                ctx.DrawEllipse(EyeWhite, null, new Point(42, 46), 3.6, 3.8);
                ctx.DrawEllipse(UiPalette.Teal, null, new Point(27.5, 46), 2.1, 2.1);
                ctx.DrawEllipse(UiPalette.Teal, null, new Point(41.5, 46), 2.1, 2.1);
                ctx.DrawEllipse(EyeWhite, null, new Point(26.8, 44.8), 1.0, 1.0);
                ctx.DrawEllipse(EyeWhite, null, new Point(40.8, 44.8), 1.0, 1.0);
            }
            else
            {
                ctx.DrawEllipse(EyeWhite, null, new Point(28, 46.5), 3.4, 3.6);
                ctx.DrawEllipse(EyeWhite, null, new Point(42, 46.5), 3.4, 3.6);
                ctx.DrawEllipse(EyeDark, null, new Point(27.5, 46.8), 2.0, 2.2);
                ctx.DrawEllipse(EyeDark, null, new Point(41.5, 46.8), 2.0, 2.2);
                ctx.DrawEllipse(EyeWhite, null, new Point(26.7, 45.4), 1.0, 1.0);
                ctx.DrawEllipse(EyeWhite, null, new Point(40.7, 45.4), 1.0, 1.0);
            }
        }

        private void DrawMikanCat(DrawingContext ctx)
        {
            // Curled orange tail
            using (ctx.PushTransform(Matrix.CreateTranslation(-70, -64) * Matrix.CreateRotation(_tailAngle * Math.PI / 180.0) * Matrix.CreateTranslation(70, 64)))
            {
                ctx.DrawLine(CatTailPen, new Point(68, 65), new Point(84, 52));
                ctx.DrawEllipse(CatBelly, null, new Point(84, 52), 3.5, 3.5);
            }

            // Chubby sitting body
            ctx.DrawEllipse(CatOrange, CatOutline, new Point(48, 61), 22, 17);
            ctx.DrawEllipse(CatBelly, null, new Point(48, 64), 13, 11);

            // Ears
            ctx.DrawGeometry(CatOrange, CatOutline, CatLeftEarGeo);
            ctx.DrawGeometry(CatOrange, CatOutline, CatRightEarGeo);
            ctx.DrawGeometry(CatEarInner, null, CatLeftEarInnerGeo);
            ctx.DrawGeometry(CatEarInner, null, CatRightEarInnerGeo);

            // Round head
            ctx.DrawEllipse(CatOrange, CatOutline, new Point(48, 42), 23, 19);

            // Forehead tabby stripes
            ctx.DrawRectangle(CatStripe, null, new Rect(46.5, 24, 3, 7), 1.5, 1.5);
            ctx.DrawRectangle(CatStripe, null, new Rect(40.5, 25, 2.5, 5.5), 1.2, 1.2);
            ctx.DrawRectangle(CatStripe, null, new Rect(53, 25, 2.5, 5.5), 1.2, 1.2);

            // Cheeks & nose
            ctx.DrawEllipse(OrcaBlush, null, new Point(33, 47), 4.0, 2.3);
            ctx.DrawEllipse(OrcaBlush, null, new Point(63, 47), 4.0, 2.3);
            ctx.DrawEllipse(CatNose, null, new Point(48, 46), 2.5, 1.8);

            // Paws (animated)
            using (ctx.PushTransform(Matrix.CreateTranslation(-48, -72) * Matrix.CreateRotation(_finAngle * 0.4 * Math.PI / 180.0) * Matrix.CreateTranslation(48, 72)))
            {
                ctx.DrawEllipse(CatBelly, CatOutline, new Point(37, 74), 6.5, 4.5);
                ctx.DrawEllipse(CatBelly, CatOutline, new Point(59, 74), 6.5, 4.5);
            }

            // Eyes
            if (_isSleeping || _isBlinking)
            {
                ctx.DrawLine(EyeClosedPen, new Point(35, 41), new Point(42, 41));
                ctx.DrawLine(EyeClosedPen, new Point(54, 41), new Point(61, 41));
            }
            else if (_isBusy)
            {
                ctx.DrawEllipse(EyeDark, null, new Point(38.5, 40.5), 3.6, 3.8);
                ctx.DrawEllipse(EyeDark, null, new Point(57.5, 40.5), 3.6, 3.8);
                ctx.DrawEllipse(UiPalette.YellowSoft, null, new Point(37.5, 39.2), 1.5, 1.5);
                ctx.DrawEllipse(UiPalette.YellowSoft, null, new Point(56.5, 39.2), 1.5, 1.5);
            }
            else
            {
                ctx.DrawEllipse(EyeDark, null, new Point(38.5, 41), 3.3, 3.5);
                ctx.DrawEllipse(EyeDark, null, new Point(57.5, 41), 3.3, 3.5);
                ctx.DrawEllipse(EyeWhite, null, new Point(37.5, 39.6), 1.2, 1.2);
                ctx.DrawEllipse(EyeWhite, null, new Point(56.5, 39.6), 1.2, 1.2);
            }
        }

        private void DrawWisp(DrawingContext ctx)
        {
            // Outer aura glow
            ctx.DrawEllipse(WispGlow, null, new Point(48, 48), 31, 29);

            // Antenna
            ctx.DrawLine(WispAntennaPen, new Point(48, 24), new Point(48, 15));
            ctx.DrawEllipse(_isBusy ? UiPalette.Teal : UiPalette.Sky, null, new Point(48, 13.5), 3.8, 3.8);

            // Floating cloud-bot body
            ctx.DrawEllipse(WispBody, WispOutline, new Point(48, 48), 24, 22);
            ctx.DrawEllipse(WispBody, WispOutline, new Point(32, 60), 9, 8);
            ctx.DrawEllipse(WispBody, WispOutline, new Point(64, 60), 9, 8);
            ctx.DrawEllipse(WispBody, WispOutline, new Point(48, 65), 13, 9);

            // Side floating hands
            using (ctx.PushTransform(Matrix.CreateTranslation(-48, -54) * Matrix.CreateRotation(_finAngle * 0.5 * Math.PI / 180.0) * Matrix.CreateTranslation(48, 54)))
            {
                ctx.DrawEllipse(WispBody, WispOutline, new Point(19, 51), 5, 4);
                ctx.DrawEllipse(WispBody, WispOutline, new Point(77, 51), 5, 4);
            }

            // Dark visor screen
            ctx.DrawRectangle(WispVisor, null, new Rect(30, 36, 36, 18), 9, 9);

            // Glowing visor eyes
            if (_isSleeping || _isBlinking)
            {
                ctx.DrawLine(CyanClosedPen, new Point(36, 45), new Point(43, 45));
                ctx.DrawLine(CyanClosedPen, new Point(53, 45), new Point(60, 45));
            }
            else if (_isBusy)
            {
                ctx.DrawRectangle(UiPalette.Teal, null, new Rect(36, 41.5, 7, 7), 2, 2);
                ctx.DrawRectangle(UiPalette.Teal, null, new Rect(53, 41.5, 7, 7), 2, 2);
                ctx.DrawEllipse(EyeWhite, null, new Point(38.5, 43.5), 1.3, 1.3);
                ctx.DrawEllipse(EyeWhite, null, new Point(55.5, 43.5), 1.3, 1.3);
            }
            else
            {
                ctx.DrawEllipse(WispCyan, null, new Point(40, 45), 3.6, 4.0);
                ctx.DrawEllipse(WispCyan, null, new Point(56, 45), 3.6, 4.0);
                ctx.DrawEllipse(EyeWhite, null, new Point(39, 43.6), 1.2, 1.2);
                ctx.DrawEllipse(EyeWhite, null, new Point(55, 43.6), 1.2, 1.2);
            }
        }

        private void DrawOverlays(DrawingContext ctx)
        {
            bool celebrating = _celebrateRemaining > 0;
            bool shakingError = _errorShakeRemaining > 0;

            if (_isSleeping)
            {
                double zOff1 = Math.Sin(_phase * 0.7) * 3.0;
                double zOff2 = Math.Cos(_phase * 0.7) * 3.0;
                DrawText(ctx, "z", 10, UiPalette.MutedText, new Point(67, 15 + zOff1), FontWeight.Bold);
                DrawText(ctx, "Z", 13, UiPalette.LightText, new Point(76, 6 + zOff2), FontWeight.Bold);
            }

            if (_isBusy && !celebrating && !shakingError)
            {
                double spY = Math.Sin(_phase * 1.6) * 2.5;
                DrawText(ctx, "✦", 12, UiPalette.Teal, new Point(76, 10 + spY), FontWeight.Bold);
            }

            if (_hasNeedsYou && !celebrating && !shakingError)
            {
                double qY = Math.Sin(_phase * 1.8) * 2.5;
                ctx.DrawEllipse(UiPalette.Amber, QuestionOutlinePen, new Point(77, 16 + qY), 9.5, 9.5);
                DrawText(ctx, "?", 12, UiPalette.DarkInk, new Point(73.5, 8.5 + qY), FontWeight.ExtraBold);
            }
            else if (_unreadOnlyCount > 0 && !celebrating && !shakingError)
            {
                string label = _unreadOnlyCount > 9 ? "•9+" : ("•" + _unreadOnlyCount);
                ctx.DrawRectangle(UiPalette.PillBgDeep, UnreadOutlinePen, new Rect(64, 6, 26, 15), 7.5, 7.5);
                DrawText(ctx, label, 9.5, UiPalette.Sky, new Point(68, 7.5), FontWeight.Bold);
            }

            if (shakingError)
            {
                double dropY = (Math.Sin(_phase * 2.2) * 0.5 + 0.5) * 4.5;
                using (ctx.PushTransform(Matrix.CreateTranslation(76, 18 + dropY)))
                {
                    ctx.DrawGeometry(SweatBrush, null, SweatDropGeo);
                }
            }

            if (celebrating)
            {
                double starY = -Math.Abs(Math.Sin(_phase * 1.4)) * 5.0;
                DrawText(ctx, "✦ ★ ✦", 11, UiPalette.YellowSoft, new Point(26, 4 + starY), FontWeight.Bold);
            }
        }

        private static void DrawText(DrawingContext ctx, string text, double size, IBrush brush, Point origin, FontWeight weight)
        {
            var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(UiPalette.SansFont, FontStyle.Normal, weight), size, brush);
            ctx.DrawText(ft, origin);
        }

        private static StreamGeometry StreamPoly(params Point[] pts)
        {
            var geo = new StreamGeometry();
            using (var gc = geo.Open())
            {
                gc.BeginFigure(pts[0], true);
                for (int i = 1; i < pts.Length; i++) gc.LineTo(pts[i]);
                gc.EndFigure(true);
            }
            return geo;
        }
    }
}
