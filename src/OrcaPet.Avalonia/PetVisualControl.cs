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
        public List<Bitmap> Waiting { get; } = new List<Bitmap>();
        public List<Bitmap> Done { get; } = new List<Bitmap>();
        public List<Bitmap> Error { get; } = new List<Bitmap>();

        public bool HasAnyValidFrame =>
            Idle.Count > 0 || Busy.Count > 0 || Sleep.Count > 0
            || Waiting.Count > 0 || Done.Count > 0 || Error.Count > 0;

        public static LoadedAvaloniaSkinFrames Load(ResolvedSkinFramePaths paths)
        {
            var frames = new LoadedAvaloniaSkinFrames();
            if (paths == null || !paths.HasAnyValidFrame) return frames;
            int w = paths.DecodePixelWidth;
            LoadList(paths.Idle, frames.Idle, w);
            LoadList(paths.Busy, frames.Busy, w);
            LoadList(paths.Sleep, frames.Sleep, w);
            LoadList(paths.Blink, frames.Blink, w);
            LoadList(paths.Waiting, frames.Waiting, w);
            LoadList(paths.Done, frames.Done, w);
            LoadList(paths.Error, frames.Error, w);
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
            DisposeList(Waiting);
            DisposeList(Done);
            DisposeList(Error);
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
        private static readonly Pen AmberEyePen = new Pen(UiPalette.Amber, 1.8, lineCap: PenLineCap.Round);
        private static readonly Pen CoralEyePen = new Pen(UiPalette.Coral, 1.9, lineCap: PenLineCap.Round);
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
        private bool _isDragging;
        private bool _hasNeedsYou;
        private int _unreadOnlyCount;
        private double _celebrateRemaining;
        private double _errorShakeRemaining;
        private double _pokeRemaining;
        private double _dropBounceRemaining;

        private bool _useMoodEngine;
        private PetMoodSnapshot _mood = new PetMoodSnapshot(PetMoodKind.Idle, 0, 0, true, false);
        private PetMoodKind _activeMood = PetMoodKind.Idle;
        private int _workloadTier;
        private double _renderOpacity = 1.0;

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
        private double _scaleX = 1.0;
        private double _scaleY = 1.0;
        private double _shadowScale = 1.0;
        private double _tailAngle;
        private double _finAngle;
        private double _raiseWave;
        private bool _isSleeping;
        private bool _isBlinking;
        private Bitmap _currentExternalBitmap;

        public SkinDefinition CurrentSkin => _skin;
        public PetMoodKind CurrentMood => _activeMood;
        public bool IsBusy =>
            _activeMood == PetMoodKind.Working
            || _activeMood == PetMoodKind.Completed
            || _activeMood == PetMoodKind.Error
            || _activeMood == PetMoodKind.WaitingConfirm
            || _activeMood == PetMoodKind.Waking
            || _isDragging
            || _pokeRemaining > 0
            || _dropBounceRemaining > 0;
        public bool IsSleeping => _activeMood == PetMoodKind.Sleeping && !_isHovered && !_isDragging && _pokeRemaining <= 0;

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

        public void ApplyMood(PetMoodSnapshot mood)
        {
            _useMoodEngine = true;
            _mood = mood;
            _isBusy = mood.Mood == PetMoodKind.Working;
            _isConnected = mood.IsConnected;
            _hasNeedsYou = mood.WaitingConfirmCount > 0;
            _workloadTier = mood.WorkloadTier;
            _activeMood = mood.Mood;
            _isSleeping = mood.Mood == PetMoodKind.Sleeping && !_isHovered && !_isDragging;
        }

        public void SetState(bool isBusy, bool isConnected)
        {
            if (isBusy && !_isBusy) _idleSeconds = 0;
            _isBusy = isBusy;
            _isConnected = isConnected;
        }

        public void SetHovered(bool hovered) => _isHovered = hovered;

        public void SetDragging(bool dragging)
        {
            if (_isDragging && !dragging)
                _dropBounceRemaining = 0.28;
            _isDragging = dragging;
            if (dragging) _idleSeconds = 0;
            InvalidateVisual();
        }

        public void TriggerPoke()
        {
            _pokeRemaining = 0.26;
            _idleSeconds = 0;
            InvalidateVisual();
        }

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
            if (_pokeRemaining > 0) _pokeRemaining = Math.Max(0, _pokeRemaining - dt);
            if (_dropBounceRemaining > 0) _dropBounceRemaining = Math.Max(0, _dropBounceRemaining - dt);

            if (_useMoodEngine)
            {
                _activeMood = _mood.Mood;
                _workloadTier = _mood.WorkloadTier;
                _isSleeping = _activeMood == PetMoodKind.Sleeping && !_isHovered && !_isDragging;
            }
            else
            {
                if (_isBusy || _celebrateRemaining > 0 || _errorShakeRemaining > 0 || _hasNeedsYou || _isDragging)
                    _idleSeconds = 0;
                else
                    _idleSeconds += dt;

                if (_errorShakeRemaining > 0) _activeMood = PetMoodKind.Error;
                else if (_hasNeedsYou) _activeMood = PetMoodKind.WaitingConfirm;
                else if (_celebrateRemaining > 0) _activeMood = PetMoodKind.Completed;
                else if (_isBusy) { _activeMood = PetMoodKind.Working; _workloadTier = Math.Max(1, _workloadTier); }
                else if (_idleSeconds >= 4.0 && !_isHovered && !_isDragging) _activeMood = PetMoodKind.Sleeping;
                else _activeMood = PetMoodKind.Idle;
                _isSleeping = _activeMood == PetMoodKind.Sleeping;
            }

            bool shakingError = _activeMood == PetMoodKind.Error;
            bool waitingConfirm = _activeMood == PetMoodKind.WaitingConfirm;
            bool celebrating = _activeMood == PetMoodKind.Completed;
            bool working = _activeMood == PetMoodKind.Working;
            bool waking = _activeMood == PetMoodKind.Waking;

            double phaseSpeed = 2.1;
            if (shakingError) phaseSpeed = 7.2;
            else if (celebrating) phaseSpeed = 6.4;
            else if (waitingConfirm) phaseSpeed = 5.2;
            else if (working) phaseSpeed = 5.4 + Math.Clamp(_workloadTier, 1, 3) * 1.1;
            else if (waking) phaseSpeed = 5.0;

            _phase += dt * phaseSpeed;
            if (_phase > Math.PI * 200) _phase -= Math.PI * 200;

            _isBlinking = false;
            if (!_isSleeping && !shakingError && !celebrating)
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

            _scaleX = 1.0;
            _scaleY = 1.0;
            _raiseWave = 0.0;

            if (_isDragging)
            {
                _bobY = -5.5 + Math.Sin(_phase * 1.2) * 1.2;
                _swayX = Math.Sin(_phase * 1.4) * 2.2;
                _tiltDeg = Math.Sin(_phase * 1.4) * 8.5;
            }
            else if (shakingError)
            {
                _bobY = 1.5;
                _swayX = Math.Sin(_phase * 3.4) * 3.8;
                _tiltDeg = Math.Sin(_phase * 3.4) * 6.5;
            }
            else if (waitingConfirm)
            {
                _bobY = -Math.Abs(Math.Sin(_phase * 0.9)) * 3.2;
                _swayX = Math.Sin(_phase * 0.6) * 1.4;
                _tiltDeg = -5.5 + Math.Sin(_phase * 0.9) * 2.2;
                _raiseWave = Math.Sin(_phase * 1.9);
            }
            else if (celebrating)
            {
                _bobY = -Math.Abs(Math.Sin(_phase * 1.4)) * 9.5;
                _swayX = Math.Sin(_phase * 0.7) * 3.0;
                _tiltDeg = Math.Sin(_phase * 1.4) * 7.5;
            }
            else if (working)
            {
                int tier = Math.Clamp(_workloadTier, 1, 3);
                double amp = 4.2 + tier * 0.9;
                _bobY = -Math.Abs(Math.Sin(_phase)) * amp;
                _swayX = Math.Sin(_phase * 0.5) * (3.2 + tier * 0.8);
                _tiltDeg = Math.Sin(_phase * 0.5) * (3.2 + tier * 0.9);
            }
            else if (waking)
            {
                double stretch = Math.Sin(_phase * 1.6) * 0.07;
                _scaleX = 1.0 - stretch * 0.6;
                _scaleY = 1.0 + Math.Abs(stretch) * 1.2;
                _bobY = -Math.Abs(Math.Sin(_phase * 1.6)) * 3.5;
                _swayX = 0;
                _tiltDeg = Math.Sin(_phase * 1.6) * 4.0;
            }
            else if (_isSleeping)
            {
                _bobY = Math.Sin(_phase * 0.65) * 1.4 + 2.2;
                _swayX = 0;
                _tiltDeg = -3.0 + Math.Sin(_phase * 0.65) * 1.0;
            }
            else
            {
                _bobY = Math.Sin(_phase) * 2.4;
                _swayX = Math.Sin(_phase * 0.35) * 1.5;
                _tiltDeg = Math.Sin(_phase * 0.35) * 1.6;
            }

            if (_pokeRemaining > 0)
            {
                double p = Math.Sin((_pokeRemaining / 0.26) * Math.PI);
                _scaleX *= 1.0 + p * 0.11;
                _scaleY *= 1.0 - p * 0.10;
                _bobY += p * 2.5;
            }
            else if (_dropBounceRemaining > 0)
            {
                double b = Math.Sin((_dropBounceRemaining / 0.28) * Math.PI);
                _scaleX *= 1.0 + b * 0.10;
                _scaleY *= 1.0 - b * 0.09;
                _bobY += b * 2.0;
            }

            double targetScale = _isHovered && !_isDragging ? 1.05 : 1.0;
            _hoverScale += (targetScale - _hoverScale) * 0.25;

            double targetOpacity = (_useMoodEngine && _mood.IsDimmed && !_isHovered && !_isDragging) ? 0.72 : 1.0;
            _renderOpacity += (targetOpacity - _renderOpacity) * 0.18;
            if (Math.Abs(Opacity - _renderOpacity) > 0.005)
                Opacity = _renderOpacity;

            _shadowScale = _isDragging
                ? 0.68
                : Math.Clamp(1.0 + (_bobY * 0.025), 0.76, 1.08);
            _tailAngle = working
                ? Math.Sin(_phase * 1.8) * (13.0 + Math.Clamp(_workloadTier, 1, 3) * 2.0)
                : (waitingConfirm ? Math.Sin(_phase * 1.4) * 10.0 : (_isSleeping ? 4.0 : Math.Sin(_phase * 0.8) * 6.0));
            _finAngle = working
                ? Math.Sin(_phase * 2.0 + 0.8) * (13.0 + Math.Clamp(_workloadTier, 1, 3) * 2.5)
                : Math.Sin(_phase * 0.8) * 4.0;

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
            else if (_activeMood == PetMoodKind.Error && _externalFrames.Error.Count > 0) { list = _externalFrames.Error; state = "error"; }
            else if (_activeMood == PetMoodKind.WaitingConfirm && _externalFrames.Waiting.Count > 0) { list = _externalFrames.Waiting; state = "waiting"; }
            else if (_activeMood == PetMoodKind.Completed && _externalFrames.Done.Count > 0) { list = _externalFrames.Done; state = "done"; }
            else if (_activeMood == PetMoodKind.Working && _externalFrames.Busy.Count > 0) { list = _externalFrames.Busy; state = "busy"; }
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
                double effectiveFps = _activeMood == PetMoodKind.Working
                    ? Math.Max(fps, 6 + Math.Clamp(_workloadTier, 1, 3))
                    : (_activeMood == PetMoodKind.WaitingConfirm || _activeMood == PetMoodKind.Completed ? Math.Max(fps, 6) : Math.Min(fps, 6));
                double frameDuration = 1.0 / effectiveFps;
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
                * Matrix.CreateScale(_hoverScale * _scaleX, _hoverScale * _scaleY)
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

            // Side flipper (raised & waving when waiting for human confirmation!)
            bool waitingConfirm = _activeMood == PetMoodKind.WaitingConfirm;
            if (waitingConfirm)
            {
                double waveDeg = -64.0 + _raiseWave * 14.0;
                using (ctx.PushTransform(Matrix.CreateTranslation(-56, -54) * Matrix.CreateRotation(waveDeg * Math.PI / 180.0) * Matrix.CreateTranslation(56, 46)))
                {
                    ctx.DrawEllipse(OrcaDark, OrcaOutline, new Point(62, 54), 10.5, 5.4);
                }
            }
            else
            {
                using (ctx.PushTransform(Matrix.CreateTranslation(-48, -62) * Matrix.CreateRotation(_finAngle * Math.PI / 180.0) * Matrix.CreateTranslation(48, 62)))
                {
                    ctx.DrawEllipse(OrcaDark, OrcaOutline, new Point(53, 66), 9.5, 5.2);
                }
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
            else if (_activeMood == PetMoodKind.Error)
            {
                DrawChevronEye(ctx, CoralEyePen, 28, 46.5, facingRight: true);
                DrawChevronEye(ctx, CoralEyePen, 42, 46.5, facingRight: false);
            }
            else if (_activeMood == PetMoodKind.Completed)
            {
                DrawHappyEye(ctx, EyeClosedLightPen, 28, 47);
                DrawHappyEye(ctx, EyeClosedLightPen, 42, 47);
            }
            else if (waitingConfirm)
            {
                ctx.DrawEllipse(EyeWhite, null, new Point(28, 45.8), 3.8, 4.0);
                ctx.DrawEllipse(EyeWhite, null, new Point(42, 45.8), 3.8, 4.0);
                ctx.DrawEllipse(UiPalette.Amber, null, new Point(28, 45.4), 2.2, 2.2);
                ctx.DrawEllipse(UiPalette.Amber, null, new Point(42, 45.4), 2.2, 2.2);
                ctx.DrawEllipse(EyeWhite, null, new Point(27.2, 44.3), 1.1, 1.1);
                ctx.DrawEllipse(EyeWhite, null, new Point(41.2, 44.3), 1.1, 1.1);
            }
            else if (_activeMood == PetMoodKind.Working)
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

            // Paws (raise right paw high when waiting for human confirmation; alternate tapping when working)
            bool waitingConfirm = _activeMood == PetMoodKind.WaitingConfirm;
            if (waitingConfirm)
            {
                ctx.DrawEllipse(CatBelly, CatOutline, new Point(37, 74), 6.5, 4.5);
                double waveDeg = -18.0 + _raiseWave * 16.0;
                using (ctx.PushTransform(Matrix.CreateTranslation(-66, -54) * Matrix.CreateRotation(waveDeg * Math.PI / 180.0) * Matrix.CreateTranslation(66, 54)))
                {
                    ctx.DrawEllipse(CatOrange, CatOutline, new Point(68, 44), 5.2, 8.2);
                    ctx.DrawEllipse(CatBelly, CatOutline, new Point(69, 36), 5.6, 4.8);
                }
            }
            else if (_activeMood == PetMoodKind.Working)
            {
                double leftY = Math.Sin(_phase * 2.2) * 2.8;
                double rightY = -leftY;
                ctx.DrawEllipse(CatBelly, CatOutline, new Point(37, 73 + leftY), 6.5, 4.5);
                ctx.DrawEllipse(CatBelly, CatOutline, new Point(59, 73 + rightY), 6.5, 4.5);
            }
            else
            {
                using (ctx.PushTransform(Matrix.CreateTranslation(-48, -72) * Matrix.CreateRotation(_finAngle * 0.4 * Math.PI / 180.0) * Matrix.CreateTranslation(48, 72)))
                {
                    ctx.DrawEllipse(CatBelly, CatOutline, new Point(37, 74), 6.5, 4.5);
                    ctx.DrawEllipse(CatBelly, CatOutline, new Point(59, 74), 6.5, 4.5);
                }
            }

            // Eyes
            if (_isSleeping || _isBlinking)
            {
                ctx.DrawLine(EyeClosedPen, new Point(35, 41), new Point(42, 41));
                ctx.DrawLine(EyeClosedPen, new Point(54, 41), new Point(61, 41));
            }
            else if (_activeMood == PetMoodKind.Error)
            {
                DrawChevronEye(ctx, EyeClosedPen, 38.5, 41, facingRight: true);
                DrawChevronEye(ctx, EyeClosedPen, 57.5, 41, facingRight: false);
            }
            else if (_activeMood == PetMoodKind.Completed)
            {
                DrawHappyEye(ctx, EyeClosedPen, 38.5, 41.5);
                DrawHappyEye(ctx, EyeClosedPen, 57.5, 41.5);
            }
            else if (waitingConfirm)
            {
                ctx.DrawEllipse(EyeDark, null, new Point(38.5, 40.3), 3.8, 4.0);
                ctx.DrawEllipse(EyeDark, null, new Point(57.5, 40.3), 3.8, 4.0);
                ctx.DrawEllipse(UiPalette.Amber, null, new Point(37.5, 39.0), 1.6, 1.6);
                ctx.DrawEllipse(UiPalette.Amber, null, new Point(56.5, 39.0), 1.6, 1.6);
            }
            else if (_activeMood == PetMoodKind.Working)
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

            bool waitingConfirm = _activeMood == PetMoodKind.WaitingConfirm;
            IBrush antennaBrush = _activeMood == PetMoodKind.Error
                ? UiPalette.Coral
                : (waitingConfirm ? UiPalette.Amber : (_activeMood == PetMoodKind.Working ? UiPalette.Teal : UiPalette.Sky));

            // Antenna
            ctx.DrawLine(WispAntennaPen, new Point(48, 24), new Point(48, 15));
            ctx.DrawEllipse(antennaBrush, null, new Point(48, 13.5), waitingConfirm ? 4.4 : 3.8, waitingConfirm ? 4.4 : 3.8);

            // Floating cloud-bot body
            ctx.DrawEllipse(WispBody, WispOutline, new Point(48, 48), 24, 22);
            ctx.DrawEllipse(WispBody, WispOutline, new Point(32, 60), 9, 8);
            ctx.DrawEllipse(WispBody, WispOutline, new Point(64, 60), 9, 8);
            ctx.DrawEllipse(WispBody, WispOutline, new Point(48, 65), 13, 9);

            // Side floating hands (raise right hand high when waiting for human confirmation!)
            if (waitingConfirm)
            {
                ctx.DrawEllipse(WispBody, WispOutline, new Point(19, 53), 5, 4);
                double handX = 75 + _raiseWave * 3.5;
                double handY = 25 - Math.Abs(_raiseWave) * 2.5;
                ctx.DrawEllipse(WispBody, WispOutline, new Point(handX, handY), 5.4, 4.4);
            }
            else if (_activeMood == PetMoodKind.Working)
            {
                double leftY = Math.Sin(_phase * 2.2) * 3.5;
                double rightY = -leftY;
                ctx.DrawEllipse(WispBody, WispOutline, new Point(19, 51 + leftY), 5, 4);
                ctx.DrawEllipse(WispBody, WispOutline, new Point(77, 51 + rightY), 5, 4);
            }
            else
            {
                using (ctx.PushTransform(Matrix.CreateTranslation(-48, -54) * Matrix.CreateRotation(_finAngle * 0.5 * Math.PI / 180.0) * Matrix.CreateTranslation(48, 54)))
                {
                    ctx.DrawEllipse(WispBody, WispOutline, new Point(19, 51), 5, 4);
                    ctx.DrawEllipse(WispBody, WispOutline, new Point(77, 51), 5, 4);
                }
            }

            // Dark visor screen
            ctx.DrawRectangle(WispVisor, null, new Rect(30, 36, 36, 18), 9, 9);

            // Glowing visor eyes
            if (_isSleeping || _isBlinking)
            {
                ctx.DrawLine(CyanClosedPen, new Point(36, 45), new Point(43, 45));
                ctx.DrawLine(CyanClosedPen, new Point(53, 45), new Point(60, 45));
            }
            else if (_activeMood == PetMoodKind.Error)
            {
                DrawChevronEye(ctx, CoralEyePen, 40, 45, facingRight: true);
                DrawChevronEye(ctx, CoralEyePen, 56, 45, facingRight: false);
            }
            else if (_activeMood == PetMoodKind.Completed)
            {
                DrawHappyEye(ctx, CyanClosedPen, 40, 45.5);
                DrawHappyEye(ctx, CyanClosedPen, 56, 45.5);
            }
            else if (waitingConfirm)
            {
                ctx.DrawEllipse(UiPalette.Amber, null, new Point(40, 44.8), 3.8, 4.2);
                ctx.DrawEllipse(UiPalette.Amber, null, new Point(56, 44.8), 3.8, 4.2);
                ctx.DrawEllipse(EyeWhite, null, new Point(39, 43.4), 1.3, 1.3);
                ctx.DrawEllipse(EyeWhite, null, new Point(55, 43.4), 1.3, 1.3);
            }
            else if (_activeMood == PetMoodKind.Working)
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
            bool celebrating = _activeMood == PetMoodKind.Completed;
            bool shakingError = _activeMood == PetMoodKind.Error;
            bool waitingConfirm = _activeMood == PetMoodKind.WaitingConfirm;
            bool working = _activeMood == PetMoodKind.Working;

            if (_isSleeping)
            {
                double zOff1 = Math.Sin(_phase * 0.7) * 3.0;
                double zOff2 = Math.Cos(_phase * 0.7) * 3.0;
                DrawText(ctx, "z", 10, UiPalette.MutedText, new Point(67, 15 + zOff1), FontWeight.Bold);
                DrawText(ctx, "Z", 13, UiPalette.LightText, new Point(76, 6 + zOff2), FontWeight.Bold);
            }

            if (working)
            {
                int tier = Math.Clamp(_workloadTier, 1, 3);
                double spY1 = Math.Sin(_phase * 1.6) * 2.2;
                double rightSparkY = _unreadOnlyCount > 0 ? 25.0 : 12.0;
                DrawText(ctx, "✦", 12, UiPalette.Teal, new Point(78, rightSparkY + spY1), FontWeight.Bold);
                if (tier >= 2)
                {
                    double spY2 = Math.Cos(_phase * 1.9) * 2.2;
                    DrawText(ctx, "✦", 10, UiPalette.Sky, new Point(10, 18 + spY2), FontWeight.Bold);
                }
                if (tier >= 3)
                {
                    double spY3 = Math.Sin(_phase * 2.3 + 1.1) * 2.2;
                    DrawText(ctx, "⚡", 10, UiPalette.YellowSoft, new Point(42, 1 + spY3), FontWeight.Bold);
                }
            }

            if (waitingConfirm)
            {
                double qY = Math.Sin(_phase * 1.8) * 2.6;
                ctx.DrawEllipse(UiPalette.Amber, QuestionOutlinePen, new Point(77, 15 + qY), 9.8, 9.8);
                DrawText(ctx, "?", 12.5, UiPalette.DarkInk, new Point(73.5, 7.5 + qY), FontWeight.ExtraBold);
            }
            else if (_unreadOnlyCount > 0 && !celebrating && !shakingError)
            {
                string label = _unreadOnlyCount > 9 ? "•9+" : ("•" + _unreadOnlyCount);
                ctx.DrawRectangle(UiPalette.PillBgDeep, UnreadOutlinePen, new Rect(66, 4, 26, 15), 7.5, 7.5);
                DrawText(ctx, label, 9.5, UiPalette.Sky, new Point(70, 5.5), FontWeight.Bold);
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

        private static void DrawHappyEye(DrawingContext ctx, Pen pen, double cx, double cy)
        {
            ctx.DrawLine(pen, new Point(cx - 3.2, cy + 1.0), new Point(cx, cy - 2.0));
            ctx.DrawLine(pen, new Point(cx, cy - 2.0), new Point(cx + 3.2, cy + 1.0));
        }

        private static void DrawChevronEye(DrawingContext ctx, Pen pen, double cx, double cy, bool facingRight)
        {
            double dir = facingRight ? 1.0 : -1.0;
            ctx.DrawLine(pen, new Point(cx - 2.6 * dir, cy - 2.2), new Point(cx + 2.2 * dir, cy));
            ctx.DrawLine(pen, new Point(cx + 2.2 * dir, cy), new Point(cx - 2.6 * dir, cy + 2.2));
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
