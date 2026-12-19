using System.Numerics;
using Content.Shared.Beeper.Components;
using Content.Shared.Beeper.Systems;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Item.ItemToggle.Components;
using Content.Shared.Pinpointer;
using Content.Shared.Popups;
using Robust.Shared.Map;
using Robust.Shared.Timing;

namespace Content.Server.Pinpointer;

public sealed partial class PinpointerSystem
{
    [Dependency] private BeeperSystem _beeper = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private SharedPopupSystem _popup = default!;

    private static readonly TimeSpan DetectorUpdateInterval = TimeSpan.FromSeconds(0.25);
    private readonly List<MapCoordinates> _detectableTargets = new();
    private TimeSpan _nextDetectorUpdate;

    private void InitializeDetector()
    {
        UpdatesBefore.Add(typeof(BeeperSystem));
        SubscribeLocalEvent<PinpointerDetectorComponent, ItemToggledEvent>(OnDetectorToggled);
        SubscribeLocalEvent<PinpointerDetectorComponent, AfterInteractEvent>(OnScanTarget);
    }

    private void OnDetectorToggled(Entity<PinpointerDetectorComponent> ent, ref ItemToggledEvent args)
    {
        if (args.Activated)
            _nextDetectorUpdate = _timing.CurTime;
        else
            _beeper.SetMute(ent, true);
    }

    private void OnScanTarget(Entity<PinpointerDetectorComponent> ent, ref AfterInteractEvent args)
    {
        if (args.Handled || !args.CanReach || args.Target is not { } target)
            return;

        var message = HasManualLink(target) ? "pinpointer-detector-linked" : "pinpointer-detector-unlinked";
        _popup.PopupEntity(Loc.GetString(message), ent, args.User);
        args.Handled = true;
    }

    internal bool HasManualLink(EntityUid target)
    {
        var query = AllEntityQuery<PinpointerComponent>();
        while (query.MoveNext(out _, out var pinpointer))
        {
            if (pinpointer.TargetSetManually && pinpointer.Target == target)
                return true;
        }

        return false;
    }

    private void UpdateDetectors()
    {
        if (_timing.CurTime < _nextDetectorUpdate)
            return;

        _nextDetectorUpdate = _timing.CurTime + DetectorUpdateInterval;

        var targetsCollected = false;
        var detectors = EntityQueryEnumerator<PinpointerDetectorComponent, ItemToggleComponent, BeeperComponent, TransformComponent>();
        while (detectors.MoveNext(out var uid, out var detector, out var toggle, out var beeper, out var transform))
        {
            if (!toggle.Activated)
                continue;

            if (!targetsCollected)
            {
                CollectDetectableTargets();
                targetsCollected = true;
            }

            var origin = _transform.GetMapCoordinates(uid, transform);
            var distanceSquared = FindNearestSignal(origin);
            var muted = distanceSquared > detector.Range * detector.Range;
            if (beeper.IsMuted != muted)
                _beeper.SetMute(uid, muted, beeper);

            if (!muted)
            {
                FixedPoint2 scaling = MathF.Sqrt(distanceSquared) / detector.Range;
                if (beeper.IntervalScaling != scaling)
                    _beeper.SetIntervalScaling(uid, beeper, scaling);
            }
        }
    }

    private void CollectDetectableTargets()
    {
        _detectableTargets.Clear();
        var query = EntityQueryEnumerator<PinpointerComponent>();
        while (query.MoveNext(out _, out var pinpointer))
        {
            if (pinpointer.IsActive && pinpointer.TargetSetManually && pinpointer.HasTarget &&
                pinpointer.Target is { } target && _xformQuery.TryGetComponent(target, out var transform))
            {
                _detectableTargets.Add(_transform.GetMapCoordinates(target, transform));
            }
        }
    }

    private float FindNearestSignal(MapCoordinates origin)
    {
        var distanceSquared = float.PositiveInfinity;
        foreach (var target in _detectableTargets)
        {
            if (target.MapId == origin.MapId)
                distanceSquared = MathF.Min(distanceSquared, Vector2.DistanceSquared(target.Position, origin.Position));
        }

        return distanceSquared;
    }
}
