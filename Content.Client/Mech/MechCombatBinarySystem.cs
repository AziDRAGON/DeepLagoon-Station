using System.Numerics;
using Content.Shared.Mech.Components;
using Robust.Client.Graphics;
using Robust.Client.Player;
using Robust.Shared.Console;
using Robust.Shared.Enums;

namespace Content.Client.Mech;

/// <summary>Local S4 cockpit effects for shield hits and hull damage.</summary>
public sealed class MechCombatBinarySystem : EntitySystem
{
    [Dependency] private MechCombatFeedbackSystem _feedback = default!;
    [Dependency] private IEyeManager _eye = default!;
    [Dependency] private IOverlayManager _overlays = default!;
    [Dependency] private IConsoleHost _console = default!;
    [Dependency] private IPlayerManager _players = default!;

    private const string DebugCommand = "mechhitfx";
    private BinaryOverlay _overlay = default!;
    private float _previewDelay = -1f;
    private PreviewMode _previewMode;
    private TimeSpan _lastShieldEffectAt;
    private MechShieldEffect _lastShieldEffect;
    private int _collapseCues;
    private int _shieldStateCues;

    private enum PreviewMode : byte
    {
        Hull, CriticalHull, Shield, Collapse,
    }
    private int _hullCues;
    private int _shieldCues;
    private float _lastHullDamage;
    private EntityUid? _integrityMech;
    private float _lastIntegrity;
    private float _unreportedHullDamage;
    private float _fallbackDelay;
    private float _recentHullCue;
    private int _fallbackCues;
    private const float HullMatchWindow = 0.32f;

    public override void Initialize()
    {
        base.Initialize();
        _overlay = new BinaryOverlay(_eye);
        _overlays.AddOverlay(_overlay);
        _feedback.Feedback += OnFeedback;
        _console.RegisterCommand(DebugCommand, "Local S4 hit effect diagnostics.",
            "mechhitfx [preview|critical|shield|collapse]", OnDebugCommand);
    }

    public override void Shutdown()
    {
        _console.UnregisterCommand(DebugCommand);
        _feedback.Feedback -= OnFeedback;
        _overlays.RemoveOverlay(_overlay);
        _overlay.Dispose();
        base.Shutdown();
    }

    public override void FrameUpdate(float frameTime)
    {
        _overlay.Advance(frameTime);
        CheckReplicatedIntegrity(frameTime);
        if (_previewDelay < 0f)
            return;

        _previewDelay -= frameTime;
        if (_previewDelay > 0f)
            return;

        _previewDelay = -1f;
        _overlay.Preview(_previewMode);
    }

    private void CheckReplicatedIntegrity(float frameTime)
    {
        _recentHullCue = MathF.Max(0f, _recentHullCue - frameTime);
        if (_players.LocalEntity is not { } pilot || !TryComp<MechPilotComponent>(pilot, out var rider) ||
            !TryComp<MechUpgradesComponent>(rider.Mech, out var upgrades) || !TryComp<MechComponent>(rider.Mech, out var mech) ||
            mech.PilotSlot?.ContainedEntity != pilot || mech.Broken)
        {
            _integrityMech = null;
            _unreportedHullDamage = 0f;
            _overlay.Critical = false;
            return;
        }

        var integrity = mech.Integrity.Float();
        var maximum = mech.MaxIntegrity.Float();
        _overlay.Critical = maximum > 0f && integrity / maximum < 0.35f;
        if (_integrityMech != rider.Mech)
        {
            _integrityMech = rider.Mech;
            _lastIntegrity = integrity;
            _lastShieldEffectAt = upgrades.EffectAt;
            _lastShieldEffect = upgrades.Effect;
            _unreportedHullDamage = 0f;
            return;
        }

        // Also consume the existing replicated effect marker if there is no combat pulse.
        // Record all marker changes, but show only impacts and collapses, not toggles.
        if (_lastShieldEffectAt != upgrades.EffectAt || _lastShieldEffect != upgrades.Effect)
        {
            _lastShieldEffectAt = upgrades.EffectAt;
            _lastShieldEffect = upgrades.Effect;
            switch (upgrades.Effect)
            {
                case MechShieldEffect.Hit:
                    if (_overlay.TriggerShield(collapsed: false))
                        _shieldStateCues++;
                    break;
                case MechShieldEffect.Collapse:
                    if (_overlay.TriggerShield(collapsed: true))
                        _shieldStateCues++;
                    break;
            }
        }

        // Wait for a matching hull event before showing the fallback, so one hit does not start two effects.
        var damage = _lastIntegrity - integrity;
        _lastIntegrity = integrity;
        if (damage > 0f && _recentHullCue <= 0f)
        {
            if (_unreportedHullDamage <= 0f)
                _fallbackDelay = HullMatchWindow;
            _unreportedHullDamage += damage;
        }

        if (_unreportedHullDamage <= 0f)
            return;

        _fallbackDelay -= frameTime;
        if (_fallbackDelay > 0f)
            return;

        _fallbackCues++;
        _overlay.Burst(_unreportedHullDamage);
        _unreportedHullDamage = 0f;
    }

    private void OnDebugCommand(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length != 0)
        {
            PreviewMode? mode = args.Length == 1
                ? args[0].ToLowerInvariant() switch
                {
                    "preview" => (PreviewMode?) PreviewMode.Hull,
                    "critical" => PreviewMode.CriticalHull,
                    "shield" => PreviewMode.Shield,
                    "collapse" => PreviewMode.Collapse,
                    _ => null,
                }
                : null;
            if (mode is not { } preview)
            {
                shell.WriteLine("Usage: mechhitfx [preview|critical|shield|collapse]");
                return;
            }

            _previewMode = preview;
            _previewDelay = 1.5f;
            shell.WriteLine("Local preview in 1.5 seconds. Close the console.");
            return;
        }

        shell.WriteLine($"S4 cues: hull={_hullCues} shield={_shieldCues} collapse={_collapseCues} shieldState={_shieldStateCues} hpFallback={_fallbackCues}; " +
            $"packets={_feedback.PulsesAccepted}/{_feedback.PulsesReceived}; last hull damage={_lastHullDamage:F1}; " +
            $"drawn digit frames={_overlay.DrawnFrames}");
    }

    private void OnFeedback(MechCombatFeedback cue)
    {
        switch (cue.Cue)
        {
            case MechCombatCue.HullHit when cue.Amount > 0f:
                _hullCues++;
                _recentHullCue = HullMatchWindow;
                _unreportedHullDamage = 0f;
                _lastHullDamage = cue.Amount;
                _overlay.Burst(cue.Amount);
                break;
            case MechCombatCue.ShieldHit:
                _shieldCues++;
                _overlay.TriggerShield(collapsed: false);
                break;
            case MechCombatCue.ShieldCollapse:
                _collapseCues++;
                _overlay.TriggerShield(collapsed: true);
                break;
            case MechCombatCue.Reset:
                _previewDelay = -1f;
                _integrityMech = null;
                _unreportedHullDamage = 0f;
                _recentHullCue = 0f;
                _overlay.Clear();
                break;
        }
    }

    private sealed class BinaryOverlay(IEyeManager eye) : Overlay
    {
        private const float RainInterval = 0.42f;
        private const float ColumnStagger = 0.055f;
        private const float DigitStagger = 0.09f;
        private const float DigitFadeIn = 0.20f;
        private const float DigitHold = 0.36f;
        private const float DigitFadeOut = 0.88f;
        private const float DigitDuration = DigitFadeIn + DigitHold + DigitFadeOut;
        private const int MaxBursts = 2;
        private const int MaxColumns = 7;
        private const int DigitWidth = 5;
        private const int DigitHeight = 7;
        private static readonly Color Green = Color.FromHex("#77F5A6");
        private static readonly Color CriticalRed = Color.FromHex("#FF525F");
        private static readonly Color ShieldBlue = Color.FromHex("#62D9FF");
        private static readonly Color CollapseBlue = Color.FromHex("#B1E9FF");
        private const float ShieldHitDuration = 1.20f;
        private const float ShieldCollapseDuration = 0.78f;
        private const float ShieldDuplicateWindow = 0.23f;

        // One bit per pixel, most-significant column first.
        private static readonly byte[] ZeroRows =
            [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110];
        private static readonly byte[] OneRows =
            [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110];
        // Separate narrow lanes with an open strip around the aim point.
        private static readonly float[] Lanes = [0.08f, 0.17f, 0.25f, 0.32f, 0.64f, 0.70f, 0.80f, 0.90f];

        private readonly Column[] _columns = new Column[MaxBursts * MaxColumns];
        private readonly Random _random = new();
        private int _slot;
        private float _cooldown;
        private float _criticalPreview;
        private float _shieldHit;
        private float _shieldCollapse;
        private float _shieldGate;
        private float _collapseGate;

        public override OverlaySpace Space => OverlaySpace.ScreenSpace;
        public int DrawnFrames { get; private set; }
        public bool Critical { get; set; }

        public void Preview(PreviewMode mode)
        {
            switch (mode)
            {
                case PreviewMode.Shield:
                    _shieldGate = 0f;
                    _shieldCollapse = 0f;
                    TriggerShield(collapsed: false);
                    break;
                case PreviewMode.Collapse:
                    _collapseGate = 0f;
                    TriggerShield(collapsed: true);
                    break;
                default:
                    _criticalPreview = mode == PreviewMode.CriticalHull ? 2.6f : 0f;
                    _cooldown = 0f;
                    Burst(35f);
                    break;
            }
        }

        public bool TriggerShield(bool collapsed)
        {
            if (collapsed)
            {
                if (_collapseGate > 0f)
                    return false;

                _collapseGate = ShieldDuplicateWindow;
                _shieldHit = 0f;
                _shieldCollapse = ShieldCollapseDuration;
                return true;
            }

            if (_shieldGate > 0f || _shieldCollapse > 0f)
                return false;

            _shieldGate = ShieldDuplicateWindow;
            _shieldHit = ShieldHitDuration;
            return true;
        }

        public void Clear()
        {
            Array.Clear(_columns, 0, _columns.Length);
            _slot = 0;
            _cooldown = 0f;
            _criticalPreview = 0f;
            _shieldHit = _shieldCollapse = _shieldGate = _collapseGate = 0f;
            Critical = false;
        }

        public void Advance(float frameTime)
        {
            _cooldown = MathF.Max(0f, _cooldown - frameTime);
            _criticalPreview = MathF.Max(0f, _criticalPreview - frameTime);
            _shieldHit = MathF.Max(0f, _shieldHit - frameTime);
            _shieldCollapse = MathF.Max(0f, _shieldCollapse - frameTime);
            _shieldGate = MathF.Max(0f, _shieldGate - frameTime);
            _collapseGate = MathF.Max(0f, _collapseGate - frameTime);
            for (var i = 0; i < _columns.Length; i++)
                _columns[i].Remaining = MathF.Max(0f, _columns[i].Remaining - frameTime);
        }

        public void Burst(float damage)
        {
            if (_cooldown > 0f)
                return;

            _cooldown = RainInterval;
            var strength = Math.Clamp(damage / 45f, 0f, 1f);
            var first = _slot * MaxColumns;
            _slot = (_slot + 1) % MaxBursts;
            Array.Clear(_columns, first, MaxColumns);
            var count = 5 + (int) (strength * 2f);
            var laneOffset = _random.Next(Lanes.Length);
            for (var i = 0; i < count; i++)
            {
                var lane = Lanes[(laneOffset + i * 3) % Lanes.Length];
                var glyphCount = _random.Next(2, 7);
                int bits = _random.Next(1 << glyphCount);
                // The columns start at different heights, not all at the top edge.
                var y = (i % 2 == 0 ? 0.055f : 0.47f) + _random.NextSingle() * 0.13f;
                var wander = (_random.NextSingle() - 0.5f) * 0.04f;
                var scale = 0.9f + _random.NextSingle() * 0.46f;
                var delay = i * ColumnStagger + _random.NextSingle() * 0.035f;
                var lifetime = delay + (glyphCount - 1) * DigitStagger + DigitDuration;
                _columns[first + i] = new Column(lane, y, wander, scale, bits, glyphCount, delay, lifetime, lifetime);
            }
        }

        protected override void Draw(in OverlayDrawArgs args)
        {
            // Screen overlays receive the actual host control. Bind to the game
            // viewport, not to the Eye instance supplied by its renderer.
            if (args.ViewportControl == null || !ReferenceEquals(args.ViewportControl, eye.MainViewport))
                return;

            var size = (Vector2) args.ViewportBounds.Size;
            if (size.X < 200f || size.Y < 160f)
                return;

            var origin = (Vector2) args.ViewportBounds.TopLeft;
            var handle = args.ScreenHandle;
            var drewEffect = false;
            if (_shieldCollapse > 0f)
                DrawShieldRipple(handle, origin, size, _shieldCollapse, collapsed: true);
            else if (_shieldHit > 0f)
                DrawShieldRipple(handle, origin, size, _shieldHit, collapsed: false);

            var digitColor = Critical || _criticalPreview > 0f ? CriticalRed : Green;
            var textScale = Math.Clamp(MathF.Min(size.X, size.Y) / 720f, 0.85f, 1.6f);
            foreach (var column in _columns)
            {
                if (column.Remaining <= 0f)
                    continue;

                var elapsed = column.Lifetime - column.Remaining - column.Delay;
                if (elapsed < 0f)
                    continue;

                var progress = elapsed / (column.Lifetime - column.Delay);
                // Integral cell size and position keep every glyph aligned to real screen pixels.
                var cell = Math.Clamp((int) MathF.Round(2f * textScale * column.Scale), 1, 4);
                var glyphHeight = DigitHeight * cell;
                var x = (column.X + column.Wander * progress) * size.X;
                var step = MathF.Max(glyphHeight + 3f * cell, size.Y * 0.038f);
                var y = (column.Y + 0.095f * progress) * size.Y;
                for (var i = 0; i < column.Count; i++)
                {
                    var glyphAge = elapsed - i * DigitStagger;
                    if (glyphAge <= 0f)
                        break;
                    if (glyphAge >= DigitDuration)
                        continue;

                    var fadeIn = Smooth01(glyphAge / DigitFadeIn);
                    var fadeOut = 1f - Smooth01((glyphAge - DigitFadeIn - DigitHold) / DigitFadeOut);
                    var alpha = fadeIn * fadeOut * (0.90f - i * 0.045f);
                    var top = y + i * step;
                    if (top + glyphHeight + 3f >= size.Y)
                        break;

                    var glyph = (column.Bits & (1 << i)) == 0 ? ZeroRows : OneRows;
                    var point = new Vector2(MathF.Round(origin.X + x - DigitWidth * cell * 0.5f),
                        MathF.Round(origin.Y + top));
                    DrawDigit(handle, point, cell, glyph, digitColor.WithAlpha(alpha));
                    drewEffect = true;
                }
            }

            if (drewEffect)
                DrawnFrames++;
        }

        private static void DrawShieldRipple(DrawingHandleScreen handle, Vector2 origin, Vector2 size, float remaining, bool collapsed)
        {
            var lifetime = collapsed ? ShieldCollapseDuration : ShieldHitDuration;
            var t = 1f - remaining / lifetime;
            var fade = Smooth01(remaining / (collapsed ? 0.64f : 0.95f));
            var shortest = MathF.Min(size.X, size.Y);
            var edge = shortest * (collapsed ? 0.074f : 0.043f);
            var color = collapsed ? CollapseBlue : ShieldBlue;

            // Feathered edge bands, rendered once each with no fill over the aim point.
            const int bands = 7;
            for (var i = 0; i < bands; i++)
            {
                var falloff = 1f - (float) i / bands;
                DrawFrame(handle, origin, size, edge * i / bands, edge / bands,
                    color.WithAlpha((collapsed ? 0.43f : 0.11f) * fade * falloff * falloff));
            }

            var wave = shortest * (0.007f + (collapsed ? 0.092f : 0.056f) * Smooth01(t));
            var stroke = MathF.Max(1f, shortest * (collapsed ? 0.004f : 0.0025f));
            DrawFrame(handle, origin, size, wave, stroke, color.WithAlpha((collapsed ? 0.68f : 0.26f) * fade));
            if (collapsed)
                DrawFrame(handle, origin, size, wave * 0.54f, stroke, ShieldBlue.WithAlpha(0.34f * fade));
        }

        private static void DrawFrame(DrawingHandleScreen handle, Vector2 origin, Vector2 size, float inset, float width, Color color)
        {
            var offset = new Vector2(inset);
            var lo = origin + offset;
            var hi = origin + size - offset;
            handle.DrawRect(new UIBox2(lo, new Vector2(hi.X, lo.Y + width)), color);
            handle.DrawRect(new UIBox2(new Vector2(lo.X, hi.Y - width), hi), color);
            handle.DrawRect(new UIBox2(new Vector2(lo.X, lo.Y + width), new Vector2(lo.X + width, hi.Y - width)), color);
            handle.DrawRect(new UIBox2(new Vector2(hi.X - width, lo.Y + width), new Vector2(hi.X, hi.Y - width)), color);
        }

        private static void DrawDigit(DrawingHandleScreen handle, Vector2 origin, int cell, byte[] glyph, Color color)
        {
            for (var row = 0; row < DigitHeight; row++)
            {
                var mask = glyph[row];
                var x = 0;
                while (x < DigitWidth)
                {
                    if ((mask & (1 << (DigitWidth - 1 - x))) == 0)
                    {
                        x++;
                        continue;
                    }

                    var start = x++;
                    while (x < DigitWidth && (mask & (1 << (DigitWidth - 1 - x))) != 0)
                        x++;

                    var topLeft = origin + new Vector2(start * cell, row * cell);
                    var bottomRight = origin + new Vector2(x * cell, (row + 1) * cell);
                    handle.DrawRect(new UIBox2(topLeft, bottomRight), color);
                }
            }
        }

        private static float Smooth01(float value)
        {
            var t = Math.Clamp(value, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private record struct Column(float X, float Y, float Wander, float Scale, int Bits, int Count, float Delay, float Lifetime, float Remaining);
    }
}
