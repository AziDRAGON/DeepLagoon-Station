using System.Numerics;
using Content.Client.Mech;
using Content.Shared.Mech.Components;
using Robust.Client.Graphics;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Timing;

namespace Content.Client.Shuttles.UI;

public partial class ShuttleNavControl
{
    internal BoxContainer GetTacticalModeButtons()
    {
        _radarModeButtons ??= CreateRadarModeButtons();
        _radarModeButtons.Orphan();
        UpdatePanningControls();
        return _radarModeButtons;
    }

    private static readonly Color TacticalCyan = Color.FromHex("#84D9EA");
    private static readonly Color TacticalRed = Color.FromHex("#FF727D");
    private static readonly Color TacticalGreen = Color.FromHex("#6FE0AD");
    private static readonly Color TacticalMuted = Color.FromHex("#849EAE");
    private static readonly Color TacticalAmber = Color.FromHex("#FFBC73");
    private static readonly Color TacticalPanel = Color.FromHex("#101D29");
    private static readonly Color TacticalGrid = Color.FromHex("#244454");

    private static readonly Color NewContactFrameColor = Color.FromHex("#FFAE3D");
    private const float NewContactApproachSeconds = 0.9f;
    private const float NewContactFadeSeconds = 1.2f;

    // Size in UI units, not world units: changing the marker never changes radar range.
    private float SignatureMarkerScale => RadarBlipSize * UIScale *
        (IsMechRadar && !ShowIFFDetailed ? 0.70f : 1f);

    private float TacticalRadius => MathF.Min(ScaledMinimapRadius,
        MathF.Min(PixelSize.X, PixelSize.Y) * 0.5f);

    private void DrawTacticalBacking(DrawingHandleScreen handle)
    {
        var center = (Vector2) PixelSize * 0.5f;
        var radius = TacticalRadius;
        if (radius <= 0f)
            return;

        var background = Color.FromHex("#0B1721");
        if (CircularRadar)
            handle.DrawCircle(center, radius, background, true);
        else
            handle.DrawRect(new UIBox2(Vector2.Zero, (Vector2) PixelSize), background);

        // The square grid is clipped to the circular radar when necessary.
        var step = MathF.Max(16f * UIScale, radius / 8f);
        for (var i = -8; i <= 8; i++)
        {
            var offset = i * step;
            if (MathF.Abs(offset) >= radius)
                continue;

            var extent = MathF.Sqrt(MathF.Max(0f, radius * radius - offset * offset));
            var color = TacticalGrid.WithAlpha(i == 0 ? 0.85f : 0.46f);
            handle.DrawLine(center + new Vector2(offset, -extent), center + new Vector2(offset, extent), color);
            handle.DrawLine(center + new Vector2(-extent, offset), center + new Vector2(extent, offset), color);
        }
    }

    private void DrawTacticalRings(DrawingHandleScreen handle)
    {
        var center = (Vector2) PixelSize * 0.5f;
        var radius = TacticalRadius;
        if (radius <= 0f || MinimapScale <= 0f)
            return;

        for (var i = 1; i <= 4; i++)
        {
            var ring = radius * i / 4f;
            handle.DrawCircle(center, ring, TacticalCyan.WithAlpha(i == 4 ? 0.52f : 0.23f), false);
            if (i == 4 || ring < 24f * UIScale)
                continue;

            var text = $"{ring / MinimapScale:F0} m";
            var scale = 0.70f * UIScale;
            var size = handle.GetDimensions(Font, text, scale);
            handle.DrawString(Font, center + new Vector2(ring - size.X / 2f, 4f * UIScale),
                text, scale, TacticalCyan.WithAlpha(0.65f));
        }

        for (var i = 0; i < 48; i++)
        {
            var theta = i * MathF.Tau / 48f;
            var direction = new Vector2(MathF.Cos(theta), MathF.Sin(theta));
            var length = (i % 4 == 0 ? 7f : 3f) * UIScale;
            handle.DrawLine(center + direction * MathF.Max(0f, radius - length),
                center + direction * radius, TacticalCyan.WithAlpha(i % 4 == 0 ? 0.65f : 0.26f));
        }
    }

    private void DrawTacticalNewContacts(DrawingHandleScreen handle, float markerScale)
    {
        if (!IsMechRadar || _newContactStarts.Count == 0)
            return;

        var now = IoCManager.Resolve<IGameTiming>().RealTime;
        var frameRadius = MathF.Max(10f * UIScale, markerScale * 0.75f);
        foreach (var signature in _signatures)
        {
            if (!TryGetNewContactAge(signature.WarningContact, now, out var age))
                continue;

            if (age < NewContactApproachSeconds)
            {
                var t = age / NewContactApproachSeconds;
                var settle = t * t * (3f - 2f * t);
                var spread = 1f - settle;
                var halfLength = frameRadius * (0.48f + 0.52f * settle);
                var color = NewContactFrameColor.WithAlpha(0.65f + 0.35f * settle);
                for (var side = 0; side < 4; side++)
                {
                    var angle = -MathF.PI / 2f + side * MathF.PI / 2f + 0.30f * spread;
                    var normal = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    var tilt = angle + MathF.PI / 2f + (side % 2 == 0 ? 0.22f : -0.40f) * spread;
                    var tangent = new Vector2(MathF.Cos(tilt), MathF.Sin(tilt));
                    var distance = frameRadius + (17f + 2f * side) * UIScale * spread;
                    var center = signature.Point + normal * distance + tangent * (side - 1.5f) * UIScale * 4f * spread;
                    handle.DrawLine(center - tangent * halfLength, center + tangent * halfLength, color);
                }
                continue;
            }

            var extent = new Vector2(frameRadius);
            handle.DrawRect(new UIBox2(signature.Point - extent, signature.Point + extent),
                NewContactFrameColor.WithAlpha(GetNewContactOpacity(age)), filled: false);
        }
    }

    private bool TryGetNewContactAge(NetEntity? contact, TimeSpan now, out float age)
    {
        age = 0f;
        if (contact is not { } key || !_newContactStarts.TryGetValue(key, out var started))
            return false;

        age = (float) (now - started).TotalSeconds;
        return age >= 0f && age < MechCombatAudioSystem.ContactWarningSeconds;
    }

    private static float GetNewContactOpacity(float age)
    {
        if (age < NewContactApproachSeconds)
        {
            var t = age / NewContactApproachSeconds;
            return 0.65f + 0.35f * t * t * (3f - 2f * t);
        }

        // Keep the highlight perceptible even at the dim point of each blink.
        var blink = 0.74f + 0.26f * MathF.Cos((age - NewContactApproachSeconds) * MathF.Tau / 1.05f);
        var remaining = MechCombatAudioSystem.ContactWarningSeconds - age;
        return blink * Math.Clamp(remaining / NewContactFadeSeconds, 0f, 1f);
    }

    private const float MechEdgePlateRadius = 12f;
    private static readonly Color MechEdgeRim = Color.FromHex("#E7F9FF");
    private readonly List<MechEdgeMarker> _mechEdgeMarkers = new();
    private readonly Vector2[] _mechEdgeTriangle = new Vector2[3];
    private readonly record struct MechEdgeMarker(OffscreenSignature Signature, Vector2 Tip, Vector2 Direction,
        Vector2 PlateCenter);

    private float? MechEdgeViewportRadius => CircularRadar ? TacticalRadius : null;

    private void PrepareMechEdgeMarkers()
    {
        _mechEdgeMarkers.Clear();
        var viewport = (Vector2) PixelSize;
        var scale = UIScale;
        var extent = new Vector2((MechEdgePlateRadius + 2f) * scale);

        foreach (var signature in _offscreenSignatures)
        {
            if (!TryGetOffscreenSignaturePoint(signature.Point, viewport, MechEdgeViewportRadius, 13f * scale, out var tip))
                continue;

            var direction = Vector2.Normalize(signature.Point - viewport * 0.5f);
            var center = tip - direction * (8f * scale);
            // Nearly aligned contacts can share a bearing. Stagger inwards, never sideways.
            var laneSpacing = (2f * MechEdgePlateRadius + 2f) * scale;
            for (var lane = 0; lane < 2; lane++)
            {
                var overlap = false;
                foreach (var other in _mechEdgeMarkers)
                {
                    if (Vector2.DistanceSquared(center, other.PlateCenter) >= laneSpacing * laneSpacing)
                        continue;

                    overlap = true;
                    break;
                }

                if (!overlap || Vector2.Dot(center - viewport * 0.5f, direction) <= laneSpacing * 1.5f)
                    break;

                center -= direction * laneSpacing;
                tip -= direction * laneSpacing;
            }
            _mechEdgeMarkers.Add(new MechEdgeMarker(signature, tip, direction, center));

            // Reserve every marker before laying out labels, so even crowded edge arrows stay readable.
            _occupiedLabelBounds.Add(new UIBox2(center - extent, center + extent));
        }
    }

    private void DrawMechEdgeMarkers(DrawingHandleScreen handle)
    {
        if (_mechEdgeMarkers.Count == 0)
            return;

        var scale = UIScale;
        var fontScale = SignatureTitleScale * scale;
        var now = IoCManager.Resolve<IGameTiming>().RealTime;

        foreach (var marker in _mechEdgeMarkers)
        {
            var signature = marker.Signature;
            var label = signature.Distance is { } distance
                ? $"{ShortenMechLabel(signature.Name, 12)} · {distance}"
                : signature.Name;
            if (!TryPlaceMechEdgeLabel(handle, marker, label, fontScale, out var bounds))
            {
                if (signature.Distance is not { } compact)
                    continue;
                label = compact;
                if (!TryPlaceMechEdgeLabel(handle, marker, label, fontScale, out bounds))
                    continue;
            }

            _occupiedLabelBounds.Add(bounds);
            var pad = new Vector2(3f, 1f) * scale;
            var leaderStart = marker.PlateCenter - marker.Direction * (MechEdgePlateRadius * scale);
            DrawLabelConnector(handle, leaderStart, bounds, MechEdgeRim.WithAlpha(0.75f));
            handle.DrawRect(new UIBox2(bounds.TopLeft - pad, bounds.BottomRight + pad), TacticalPanel.WithAlpha(0.90f));
            handle.DrawString(Font, bounds.TopLeft, label, fontScale, signature.Color);
        }

        // Paint all plates before any triangles: one plate must not cover a neighbouring arrow.
        foreach (var marker in _mechEdgeMarkers)
            handle.DrawCircle(marker.PlateCenter, MechEdgePlateRadius * scale, TacticalPanel.WithAlpha(0.96f), true);

        foreach (var marker in _mechEdgeMarkers)
        {
            var side = new Vector2(-marker.Direction.Y, marker.Direction.X) * scale;
            var step = marker.Direction * scale;
            var rear = marker.Tip - step * 18f;
            _mechEdgeTriangle[0] = marker.Tip;
            _mechEdgeTriangle[1] = rear + side * 8f;
            _mechEdgeTriangle[2] = rear - side * 8f;
            handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _mechEdgeTriangle, MechEdgeRim);

            _mechEdgeTriangle[0] = marker.Tip - step * 4f;
            _mechEdgeTriangle[1] = rear + step * 2f + side * 4.5f;
            _mechEdgeTriangle[2] = rear + step * 2f - side * 4.5f;
            handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _mechEdgeTriangle, marker.Signature.Color);
            if (TryGetNewContactAge(marker.Signature.WarningContact, now, out var age))
                handle.DrawPrimitives(DrawPrimitiveTopology.TriangleList, _mechEdgeTriangle,
                    NewContactFrameColor.WithAlpha(GetNewContactOpacity(age)));
        }
    }

    private bool TryPlaceMechEdgeLabel(DrawingHandleScreen handle, MechEdgeMarker marker, string label,
        float fontScale, out UIBox2 bounds)
    {
        var scale = UIScale;
        var viewport = (Vector2) PixelSize;
        var radarCenter = viewport * 0.5f;
        var radius = MechEdgeViewportRadius;
        var size = handle.GetDimensions(Font, label, fontScale);
        var halfSize = size * 0.5f;
        var tangent = new Vector2(-marker.Direction.Y, marker.Direction.X);
        var projectedHalfSize = Vector2.Dot(Vector2.Abs(marker.Direction), halfSize);
        var clearance = (MechEdgePlateRadius + 5f) * scale + projectedHalfSize;
        var padding = new Vector2(5f, 2f) * scale;

        // Prefer the inside of the radar; move left/right only if this slot is taken.
        for (var row = 0; row < 3; row++)
        {
            var rowCenter = marker.PlateCenter - marker.Direction * (clearance + row * (size.Y + 6f * scale));
            for (var column = 0; column < 5; column++)
            {
                var shift = (column + 1) / 2 * (column % 2 == 0 ? -1 : 1);
                var labelCenter = rowCenter + tangent * (shift * (size.Y + 6f * scale));
                var candidate = new UIBox2(labelCenter - halfSize, labelCenter + halfSize);
                var padded = new UIBox2(candidate.TopLeft - padding, candidate.BottomRight + padding);
                if (padded.Left < 0f || padded.Top < 0f || padded.Right > viewport.X || padded.Bottom > viewport.Y)
                    continue;
                if (radius is { } limit &&
                    (Vector2.Abs(labelCenter - radarCenter) + halfSize + padding).LengthSquared() > limit * limit)
                    continue;
                if (LabelBoundsOccupied(padded, _occupiedLabelBounds))
                    continue;

                bounds = candidate;
                return true;
            }
        }

        bounds = default;
        return false;
    }

    private void DrawTacticalHud(DrawingHandleScreen handle, EntityUid mech, bool reserveOnly)
    {
        var warnings = EntManager.System<MechCombatAudioSystem>();
        var now = IoCManager.Resolve<IGameTiming>().RealTime.TotalSeconds;
        var scale = MathF.Min(UIScale, MathF.Min(PixelSize.X / 240f, PixelSize.Y / 250f));
        if (scale <= 0f)
            return;

        // Keep warnings near the top, leaving the aim point and flight vectors unobstructed.
        var top = PixelSize.Y * (CircularRadar ? 0.10f : 0.035f);
        var width = MathF.Min(PixelSize.X * 0.78f, 190f * scale);
        var height = 23f * scale;
        if (warnings.TargetLockWarning)
        {
            var pulse = 0.5f + 0.5f * (float) Math.Cos(now * Math.Tau * 1.5f);
            DrawTacticalWarning(handle, Loc.GetString("mech-radar-incoming-lock"), TacticalRed,
                width, height, top, scale, pulse, reserveOnly);
            top += height + 4f * scale;
        }
        if (warnings.Critical)
        {
            var pulse = 0.5f + 0.5f * (float) Math.Cos(now * Math.Tau);
            DrawTacticalWarning(handle, Loc.GetString("mech-radar-critical-damage"), TacticalRed,
                width, height, top, scale, pulse, reserveOnly);
            top += height + 4f * scale;
        }
        if (warnings.CollisionWarning)
        {
            var pulse = 0.5f + 0.5f * (float) Math.Cos(now * Math.Tau * 2f);
            DrawTacticalWarning(handle, Loc.GetString("mech-radar-collision-warning"), TacticalAmber,
                width, height, top, scale, pulse, reserveOnly);
        }

        var footerHeight = 46f * scale;
        var footerTop = PixelSize.Y - footerHeight - 5f * scale;
        if (CircularRadar)
            footerTop -= PixelSize.Y * 0.035f;

        if (warnings.NewContacts > 0)
        {
            DrawTacticalWarning(handle, Loc.GetString("mech-radar-new-contact", ("count", warnings.NewContacts)),
                TacticalCyan, width, height, footerTop - height - 5f * scale, scale,
                1f, reserveOnly, warnings.ContactDisplayOpacity);
        }

        var footerWidth = MathF.Min(PixelSize.X * 0.88f, 292f * scale);
        var left = (PixelSize.X - footerWidth) * 0.5f;
        var gap = 5f * scale;
        var columnWidth = (footerWidth - gap) * 0.5f;
        var hullBounds = new UIBox2(new Vector2(left, footerTop),
            new Vector2(left + columnWidth, footerTop + footerHeight));
        var shieldBounds = new UIBox2(new Vector2(left + columnWidth + gap, footerTop),
            new Vector2(left + footerWidth, footerTop + footerHeight));
        if (reserveOnly)
        {
            _occupiedLabelBounds.Add(hullBounds);
            _occupiedLabelBounds.Add(shieldBounds);
            return;
        }

        if (!EntManager.TryGetComponent<MechComponent>(mech, out var hull))
            return;

        var integrity = hull.MaxIntegrity > 0
            ? Math.Clamp(hull.Integrity.Float() / hull.MaxIntegrity.Float(), 0f, 1f)
            : 0f;
        var hullColor = integrity <= 0.35f ? TacticalRed :
            integrity <= 0.60f ? TacticalAmber : TacticalGreen;
        DrawTacticalGauge(handle, hullBounds, Loc.GetString("mech-radar-hull"), $"{integrity * 100f:F0}%",
            integrity, scale, hullColor);

        var state = MechShieldState.Missing;
        var shieldFraction = 0f;
        if (EntManager.TryGetComponent<MechUpgradesComponent>(mech, out var upgrades))
        {
            state = upgrades.State;
            if (upgrades.Enabled && upgrades.Maximum > 0)
                shieldFraction = Math.Clamp((float) upgrades.Shield / upgrades.Maximum, 0f, 1f);
        }

        var shieldPercent = (shieldFraction * 100f).ToString("F0");
        var (shieldLabel, shieldColor) = state switch
        {
            MechShieldState.Active => (Loc.GetString("mech-radar-shield-active", ("percent", shieldPercent)), TacticalCyan),
            MechShieldState.Recovering => (Loc.GetString("mech-radar-shield-recovering", ("percent", shieldPercent)), TacticalAmber),
            MechShieldState.Broken => (Loc.GetString("mech-radar-shield-broken"), TacticalRed),
            MechShieldState.NoPower => (Loc.GetString("mech-radar-shield-no-power"), TacticalAmber),
            MechShieldState.Off => (Loc.GetString("mech-radar-shield-off"), TacticalMuted),
            _ => (Loc.GetString("mech-radar-shield-missing"), TacticalMuted),
        };
        DrawTacticalGauge(handle, shieldBounds, Loc.GetString("mech-radar-shield"), shieldLabel,
            shieldFraction, scale, shieldColor);
    }

    private void DrawTacticalGauge(DrawingHandleScreen handle, UIBox2 bounds, string title, string value,
        float fraction, float scale, Color accent)
    {
        handle.DrawRect(bounds, TacticalPanel.WithAlpha(0.92f));
        handle.DrawRect(bounds, accent.WithAlpha(0.58f), filled: false);
        var left = bounds.TopLeft.X;
        var top = bounds.TopLeft.Y;
        var width = bounds.BottomRight.X - bounds.TopLeft.X;
        var center = left + width * 0.5f;

        // Dedicated non-overlapping title, value and bar rows.
        DrawGaugeText(handle, title, center, top + 3f * scale, width - 12f * scale,
            11f * scale, 0.72f * scale, TacticalMuted);
        DrawGaugeText(handle, value, center, top + 15f * scale, width - 12f * scale,
            15f * scale, 0.96f * scale, accent);

        var innerLeft = left + 7f * scale;
        var barWidth = MathF.Max(0f, width - 14f * scale);
        var barY = top + 33f * scale;
        var barHeight = 6f * scale;
        var origin = new Vector2(innerLeft, barY);
        handle.DrawRect(new UIBox2(origin, origin + new Vector2(barWidth, barHeight)),
            Color.FromHex("#233746"));
        if (fraction > 0f)
            handle.DrawRect(new UIBox2(origin, origin + new Vector2(barWidth * fraction, barHeight)),
                accent.WithAlpha(0.93f));
        handle.DrawRect(new UIBox2(origin, origin + new Vector2(barWidth, barHeight)),
            accent.WithAlpha(0.34f), filled: false);
    }

    private void DrawGaugeText(DrawingHandleScreen handle, string text, float centerX, float top,
        float width, float height, float scale, Color color)
    {
        var size = handle.GetDimensions(Font, text, scale);
        if (size.X > 0f && size.Y > 0f)
            scale *= MathF.Min(1f, MathF.Min(width / size.X, height / size.Y));
        size = handle.GetDimensions(Font, text, scale);
        handle.DrawString(Font, new Vector2(centerX - size.X * 0.5f,
            top + (height - size.Y) * 0.5f), text, scale, color);
    }

    private void DrawTacticalFlightReadout(DrawingHandleScreen handle, Vector2 mechPoint, float speed, float rotation)
    {
        var scale = 0.78f * UIScale;
        var velocityText = $"VEL {speed:F1} m/s";
        var rotationText = $"ROT {rotation:F1}°/s";
        var velSize = handle.GetDimensions(Font, velocityText, scale);
        var rotSize = handle.GetDimensions(Font, rotationText, scale);
        var pad = 4f * UIScale;
        var width = MathF.Max(velSize.X, rotSize.X) + 2f * pad;
        var height = velSize.Y + rotSize.Y + 3f * pad;
        var position = mechPoint + new Vector2(16f, 10f) * UIScale;
        if (position.X + width > PixelSize.X)
            position.X = mechPoint.X - width - 16f * UIScale;
        position = Vector2.Clamp(position, Vector2.Zero,
            Vector2.Max(Vector2.Zero, (Vector2) PixelSize - new Vector2(width, height)));
        var bounds = new UIBox2(position, position + new Vector2(width, height));
        handle.DrawRect(bounds, TacticalPanel.WithAlpha(0.82f));
        handle.DrawRect(bounds, TacticalCyan.WithAlpha(0.35f), filled: false);
        handle.DrawString(Font, position + new Vector2(pad, pad), velocityText, scale, TacticalCyan);
        handle.DrawString(Font, position + new Vector2(pad, 2f * pad + velSize.Y), rotationText, scale, TacticalAmber);
    }

    private void DrawTacticalWarning(DrawingHandleScreen handle, string text, Color accent,
        float width, float height, float y, float scale, float pulse, bool reserveOnly, float opacity = 1f)
    {
        var left = (PixelSize.X - width) * 0.5f;
        var bounds = new UIBox2(new Vector2(left, y), new Vector2(left + width, y + height));
        if (reserveOnly)
        {
            _occupiedLabelBounds.Add(bounds);
            return;
        }

        // Never blink the warning completely off: pulse the frame, background and text.
        handle.DrawRect(bounds, TacticalPanel.WithAlpha((0.64f + 0.20f * pulse) * opacity));
        handle.DrawRect(bounds, accent.WithAlpha((0.07f + 0.20f * pulse) * opacity));
        handle.DrawRect(bounds, accent.WithAlpha((0.52f + 0.48f * pulse) * opacity), filled: false);
        handle.DrawRect(new UIBox2(new Vector2(left, y), new Vector2(left + 3f * scale, y + height)),
            accent.WithAlpha((0.68f + 0.32f * pulse) * opacity));

        var fontScale = 1.02f * scale;
        var size = handle.GetDimensions(Font, text, fontScale);
        if (size.X > width - 12f * scale)
            fontScale *= (width - 12f * scale) / size.X;
        size = handle.GetDimensions(Font, text, fontScale);
        DrawTacticalText(handle, text, PixelSize.X * 0.5f, y + (height - size.Y) * 0.5f,
            width - 12f * scale, fontScale, accent.WithAlpha((0.72f + 0.28f * pulse) * opacity));
    }

    private void DrawTacticalText(DrawingHandleScreen handle, string text, float centerX,
        float y, float maxWidth, float scale, Color color)
    {
        var size = handle.GetDimensions(Font, text, scale);
        if (size.X > maxWidth && maxWidth > 0f)
        {
            scale *= maxWidth / size.X;
            size = handle.GetDimensions(Font, text, scale);
        }

        handle.DrawString(Font, new Vector2(centerX - size.X * 0.5f, y), text, scale, color);
    }
}
