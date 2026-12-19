using System.Numerics;
using Content.Shared.Mech.Components;
using Content.Shared.Mech.EntitySystems;
using Content.Shared.Weapons.Ranged.Systems;
using Robust.Client.Graphics;
using Robust.Shared.Map;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Timing;
using Content.Client.Mech;

namespace Content.Client.Shuttles.UI;

public partial class ShuttleNavControl
{
    private string _mechAimLabel = string.Empty;
    private float _mechAimRefresh;
    private readonly List<MechAimContact> _mechAimContacts = new();
    private MechLead? _mechLead;
    private bool IsMechRadar => OnMechRadarFire != null;

    private readonly record struct MechAimContact(NetEntity Entity, Vector2 Position, Vector2? SampledVelocity);
    private readonly record struct MechLead(NetEntity Entity, EntityUid Gun, Vector2 Aim, TimeSpan LastSolution);

    private Angle GetRadarHeading(EntityUid entity) => _transform.GetWorldRotation(entity) +
        (OnMechRadarFire != null ? Angle.FromDegrees(180) : Angle.Zero);

    private void DrawMechVectors(DrawingHandleScreen handle, EntityUid mech, Matrix3x2 worldToView)
    {
        var position = _transform.GetWorldPosition(mech);
        var origin = Vector2.Transform(position, worldToView);
        var forward = _transform.GetWorldRotation(mech).RotateVec(-Vector2.UnitY);
        var heading = Vector2.Normalize(Vector2.TransformNormal(forward, worldToView));
        var tactical = EntManager.System<MechCombatFeedbackSystem>().IsActiveMech(mech);
        DrawArrowLine(handle, origin, origin + heading * 26f * UIScale,
            tactical ? TacticalCyan : Color.Orange, 7f * UIScale);

        if (ShowIFFDetailed && EntManager.TryGetComponent<MechRadarComponent>(mech, out var radar))
            handle.DrawCircle(origin, radar.RadarFireRange * MinimapScale, Color.Orange.WithAlpha(0.35f), false);

        var velocity = EntManager.System<SharedPhysicsSystem>().GetMapLinearVelocity(mech);
        var velocityOnRadar = Vector2.TransformNormal(velocity, worldToView);
        if (velocityOnRadar.LengthSquared() > 1f)
        {
            var step = velocityOnRadar * MathF.Min(1f, 76f * UIScale / velocityOnRadar.Length());
            DrawArrowLine(handle, origin, origin + step, Color.Cyan, 6f * UIScale);
        }

        if (ShowIFFDetailed)
        {
            var angularDegrees = EntManager.System<SharedPhysicsSystem>().GetMapAngularVelocity(mech) * 180f / MathF.PI;
            var telemetryScale = 0.72f * UIScale;
            var telemetryPosition = origin + new Vector2(12f, -18f) * UIScale;
            if (tactical)
                DrawTacticalFlightReadout(handle, origin, velocity.Length(), angularDegrees);
            else
            {
                handle.DrawString(Font, telemetryPosition, $"VEL: {velocity.Length():F1} m/s", telemetryScale, Color.Cyan.WithAlpha(0.78f));
                handle.DrawString(Font, telemetryPosition + new Vector2(0f, 11f) * UIScale,
                    $"ROT: {angularDegrees:F1}°/s", telemetryScale, Color.Orange.WithAlpha(0.78f));
            }
        }

        if (!_isMouseInside)
            return;

        var coordinates = GetMouseCoordinatesFromCenter();
        if (!coordinates.IsValid(EntManager))
            return;

        var target = _transform.ToMapCoordinates(coordinates).Position;
        var aim = Vector2.Transform(target, worldToView);
        var cross = 5f * UIScale;
        if (ShowIFFDetailed)
            handle.DrawLine(origin, aim, Color.Orange.WithAlpha(0.5f));
        handle.DrawLine(aim - Vector2.UnitX * cross, aim + Vector2.UnitX * cross, Color.Orange);
        handle.DrawLine(aim - Vector2.UnitY * cross, aim + Vector2.UnitY * cross, Color.Orange);
        if (!ShowIFFDetailed)
            return;

        if (_mechAimRefresh <= 0f)
        {
            _mechAimRefresh = RadarUpdateInterval;
            _mechAimLabel = Loc.GetString("mech-radar-aim",
                ("x", target.X.ToString("F0")),
                ("y", target.Y.ToString("F0")));
        }
        handle.DrawString(Font, aim + new Vector2(cross + 3f, cross), _mechAimLabel, UIScale, Color.White);
    }


    // Radar samples can arrive for a mech outside the client's PVS.
    private readonly HashSet<NetEntity> _knownWarningContacts = new();
    private readonly HashSet<NetEntity> _currentWarningContacts = new();
    private readonly Dictionary<NetEntity, TimeSpan> _newContactStarts = new();
    private readonly List<NetEntity> _expiredContactHighlights = new();

    private EntityUid? _warningMech;
    private bool _warningInitialized;
    private TimeSpan _nextWarningScan;
    private bool _collisionRisk;

    private void BeginMechWarnings()
    {
        _currentWarningContacts.Clear();
        _collisionRisk = false;
    }

    private void FinishMechWarnings(EntityUid mech)
    {
        var feedback = EntManager.System<MechCombatFeedbackSystem>();

        if (!feedback.IsActiveMech(mech))
        {
            _warningInitialized = false;
            _knownWarningContacts.Clear();
            _newContactStarts.Clear();
            _warningMech = null;
            return;
        }

        if (_warningMech != mech)
        {
            _warningMech = mech;
            _warningInitialized = false;
            _knownWarningContacts.Clear();
            _newContactStarts.Clear();
            _nextWarningScan = TimeSpan.Zero;
        }

        var now = IoCManager.Resolve<IGameTiming>().RealTime;

        if (now < _nextWarningScan)
            return;

        _nextWarningScan = now + TimeSpan.FromSeconds(0.25);

        var audio = EntManager.System<MechCombatAudioSystem>();
        var newContacts = 0;

        _expiredContactHighlights.Clear();
        foreach (var (contact, started) in _newContactStarts)
        {
            if ((now - started).TotalSeconds >= MechCombatAudioSystem.ContactWarningSeconds)
                _expiredContactHighlights.Add(contact);
        }
        foreach (var contact in _expiredContactHighlights)
            _newContactStarts.Remove(contact);

        if (_warningInitialized)
        {
            foreach (var contact in _currentWarningContacts)
            {
                if (!_knownWarningContacts.Contains(contact) && _newContactStarts.TryAdd(contact, now))
                    newContacts++;
            }
        }

        _knownWarningContacts.Clear();
        _knownWarningContacts.UnionWith(_currentWarningContacts);
        _warningInitialized = ShowIFF;

        if (newContacts > 0)
            audio.NotifyContacts(mech, newContacts);

        if (_collisionRisk)
            audio.NotifyCollision(mech);
    }


    private MechAimContact? FindMechAimContact(Vector2 cursor, MechLead? previous)
    {
        MechAimContact? closest = null;
        var best = float.PositiveInfinity;
        foreach (var contact in _mechAimContacts)
        {
            var distance = Vector2.DistanceSquared(cursor, contact.Position);
            if (previous is { } lead && lead.Entity == contact.Entity)
                distance = 0.75f * MathF.Min(distance, Vector2.DistanceSquared(cursor, lead.Aim));

            if (distance >= best)
                continue;

            best = distance;
            closest = contact;
        }

        return closest;
    }

    private NetEntity? GetMechAimCandidate(EntityCoordinates coordinates)
    {
        if (!ShowIFF || !coordinates.IsValid(EntManager))
            return null;

        var cursor = _transform.ToMapCoordinates(coordinates).Position;
        return FindMechAimContact(cursor, _mechLead)?.Entity;
    }

    private void DrawMechLead(DrawingHandleScreen handle, EntityUid mech, Matrix3x2 worldToView)
    {
        var previous = _mechLead;
        _mechLead = null;
        if (!ShowIFF || !_isMouseInside || _mechAimContacts.Count == 0 ||
            !EntManager.System<SharedGunSystem>().TryGetGun(mech, out var gun))
            return;

        if (previous?.Gun != gun.Owner)
            previous = null;

        var coordinates = GetMouseCoordinatesFromCenter();
        if (!coordinates.IsValid(EntManager) ||
            FindMechAimContact(_transform.ToMapCoordinates(coordinates).Position, previous) is not { } contact)
            return;

        var targetPosition = contact.Position;
        var velocity = contact.SampledVelocity;
        if (EntManager.TryGetEntityData(contact.Entity, out var entity, out var metadata) &&
            (metadata.Flags & MetaDataFlags.Detached) == 0 &&
            EntManager.TryGetComponent<PhysicsComponent>(entity, out var body))
        {
            // Prefer the live physics state when the contact is in PVS. Distant contacts use radar extrapolation.
            velocity = EntManager.System<SharedPhysicsSystem>().GetMapLinearVelocity(entity.Value, body);
            if (contact.SampledVelocity != null)
                targetPosition = _transform.GetWorldPosition(entity.Value);
        }

        var timing = IoCManager.Resolve<IGameTiming>();
        var now = timing.RealTime;
        var continuing = previous is { } lead && lead.Entity == contact.Entity;
        MechLead current;
        if (velocity is { } speed && EntManager.System<MechBallisticsSystem>()
                .TryGetAim(mech, gun, targetPosition, speed, out var aim))
        {
            // Resolve every render frame from the existing radar samples and soften small corrections.
            if (continuing && previous is { } last)
                aim = BlendMechLead(last.Aim, aim, (float) timing.RealFrameTime.TotalSeconds);
            current = new(contact.Entity, gun.Owner, aim, now);
        }
        else if (continuing && previous is { } last && (now - last.LastSolution).TotalSeconds <= 0.15)
        {
            current = last;
        }
        else
        {
            return;
        }

        _mechLead = current;
        var marker = Vector2.Transform(current.Aim, worldToView);
        var target = Vector2.Transform(targetPosition, worldToView);
        var color = Color.Cyan.WithAlpha(0.85f);
        if (SignatureInView(marker, PixelSize, CircularRadar, ScaledMinimapRadius))
        {
            handle.DrawLine(target, marker, color.WithAlpha(0.55f));
            handle.DrawCircle(marker, 5f * UIScale, color, false);
        }
        else if (TryGetOffscreenSignaturePoint(marker, PixelSize, SignatureViewportRadius, 4f * UIScale, out var edge))
        {
            // The arrow indicates the direction to the firing solution when it is outside the zoomed view.
            var tail = edge - Vector2.Normalize(marker - (Vector2) PixelSize / 2f) * (10f * UIScale);
            DrawArrowLine(handle, tail, edge, color, 5f * UIScale);
        }
    }

    internal static Vector2 BlendMechLead(Vector2 previous, Vector2 solution, float frameTime)
    {
        var correction = (previous - solution) * MathF.Exp(-MathF.Max(0f, frameTime) / 0.05f);
        var distance = correction.Length();
        // Keep the displayed point within the tolerance of the server's current firing solution.
        return solution + (distance > 3f ? correction * (3f / distance) : correction);
    }
}
