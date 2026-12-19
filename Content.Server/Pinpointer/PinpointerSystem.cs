using System.Linq;
using System.Numerics;
using Content.Server._Mono.Overwatch.Components;
using Content.Server.Shuttles.Events;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Pinpointer;
using Content.Shared.Sticky.Components;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Utility;

namespace Content.Server.Pinpointer;

public sealed partial class PinpointerSystem : SharedPinpointerSystem
{
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedAppearanceSystem _appearance = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private InventorySystem _inventory = default!;

    private EntityQuery<TransformComponent> _xformQuery;
    private readonly List<(MapCoordinates Position, float RangeSquared)> _jammers = new();

    public override void Initialize()
    {
        base.Initialize();
        _xformQuery = GetEntityQuery<TransformComponent>();

        SubscribeLocalEvent<PinpointerComponent, ActivateInWorldEvent>(OnActivate);
        SubscribeLocalEvent<FTLCompletedEvent>(OnLocateTarget);
        InitializeDetector();
    }

    public override bool TogglePinpointer(EntityUid uid, PinpointerComponent? pinpointer = null)
    {
        if (!Resolve(uid, ref pinpointer))
            return false;

        var isActive = !pinpointer.IsActive;
        SetActive(uid, isActive, pinpointer);
        if (isActive)
        {
            RefreshJammers();
            UpdateDirectionToTarget(uid, pinpointer);
        }
        UpdateAppearance(uid, pinpointer);
        return isActive;
    }

    private void UpdateAppearance(EntityUid uid, PinpointerComponent pinpointer, AppearanceComponent? appearance = null)
    {
        if (!Resolve(uid, ref appearance))
            return;
        _appearance.SetData(uid, PinpointerVisuals.IsActive, pinpointer.IsActive, appearance);
        _appearance.SetData(uid, PinpointerVisuals.TargetDistance, pinpointer.DistanceToTarget, appearance);
    }

    private void OnActivate(EntityUid uid, PinpointerComponent component, ActivateInWorldEvent args)
    {
        if (args.Handled || !args.Complex)
            return;

        TogglePinpointer(uid, component);

        if (!component.CanRetarget)
            LocateTarget(uid, component);

        args.Handled = true;
    }

    private void OnLocateTarget(ref FTLCompletedEvent ev)
    {
        // This feels kind of expensive, but it only happens once per hyperspace jump

        // todo: ideally, you would need to raise this event only on jumped entities
        // this code update ALL pinpointers in game
        var query = EntityQueryEnumerator<PinpointerComponent>();

        while (query.MoveNext(out var uid, out var pinpointer))
        {
            if (pinpointer.CanRetarget)
                continue;

            LocateTarget(uid, pinpointer);
        }
    }

    private void LocateTarget(EntityUid uid, PinpointerComponent component)
    {
        // try to find target from whitelist
        if (component.IsActive && component.Component != null)
        {
            if (!EntityManager.ComponentFactory.TryGetRegistration(component.Component, out var reg))
            {
                Log.Error($"Unable to find component registration for {component.Component} for pinpointer!");
                DebugTools.Assert(false);
                return;
            }

            var target = FindTargetFromComponent(uid, reg.Type);
            SetTarget(uid, target, component);
        }
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        RefreshJammers();

        // because target or pinpointer can move
        // we need to update pinpointers arrow each frame
        var query = EntityQueryEnumerator<PinpointerComponent>();
        while (query.MoveNext(out var uid, out var pinpointer))
        {
            UpdateDirectionToTarget(uid, pinpointer);
        }

        UpdateDetectors();
    }

    /// <summary>
    ///     Try to find the closest entity from whitelist on a current map
    ///     Will return null if can't find anything
    /// </summary>
    private EntityUid? FindTargetFromComponent(EntityUid uid, Type whitelist, TransformComponent? transform = null)
    {
        _xformQuery.Resolve(uid, ref transform, false);

        if (transform == null)
            return null;

        // sort all entities in distance increasing order
        var mapId = transform.MapID;
        var l = new SortedList<float, EntityUid>();
        var worldPos = _transform.GetWorldPosition(transform);

        foreach (var (otherUid, _) in EntityManager.GetAllComponents(whitelist))
        {
            if (!_xformQuery.TryGetComponent(otherUid, out var compXform) || compXform.MapID != mapId)
                continue;

            var dist = (_transform.GetWorldPosition(compXform) - worldPos).LengthSquared();
            l.TryAdd(dist, otherUid);
        }

        // return uid with a smallest distance
        return l.Count > 0 ? l.First().Value : null;
    }

    /// <summary>
    ///     Update direction from pinpointer to selected target (if it was set)
    /// </summary>
    protected override void UpdateDirectionToTarget(EntityUid uid, PinpointerComponent? pinpointer = null)
    {
        if (!Resolve(uid, ref pinpointer))
            return;

        if (!pinpointer.IsActive)
            return;

        var direction = CalculateDirection(uid, pinpointer);
        var oldDist = pinpointer.DistanceToTarget;
        TrySetArrowAngle(uid, direction?.ToWorldAngle() ?? Angle.Zero, pinpointer);
        SetDistance(uid, direction is { } offset ? CalculateDistance(offset, pinpointer) : Distance.Unknown, pinpointer);
        if (oldDist != pinpointer.DistanceToTarget)
            UpdateAppearance(uid, pinpointer);
    }

    private Vector2? CalculateDirection(EntityUid uid, PinpointerComponent pinpointer)
    {
        if (pinpointer.Target is not { } target || TerminatingOrDeleted(target) ||
            !_xformQuery.TryGetComponent(uid, out var sourceTransform) ||
            !_xformQuery.TryGetComponent(target, out var targetTransform) ||
            sourceTransform.MapID == MapId.Nullspace || sourceTransform.MapID != targetTransform.MapID)
        {
            return null;
        }

        if (pinpointer.TargetSetManually && IsHiddenInContainer(target, targetTransform))
            return null;

        var sourcePosition = _transform.GetWorldPosition(sourceTransform, _xformQuery);
        var targetPosition = _transform.GetWorldPosition(targetTransform, _xformQuery);
        var offset = targetPosition - sourcePosition;
        if (pinpointer.MaxRange > 0 && offset.LengthSquared() > pinpointer.MaxRange * pinpointer.MaxRange)
            return null;

        foreach (var (position, rangeSquared) in _jammers)
        {
            if (position.MapId == sourceTransform.MapID &&
                (Vector2.DistanceSquared(position.Position, sourcePosition) <= rangeSquared ||
                 Vector2.DistanceSquared(position.Position, targetPosition) <= rangeSquared))
            {
                return null;
            }
        }

        return offset;
    }

    private bool IsHiddenInContainer(EntityUid target, TransformComponent transform)
    {
        while (transform.ParentUid.Valid)
        {
            if (_containers.TryGetContainingContainer((target, transform), out var container) &&
                !_hands.IsHolding(container.Owner, target) &&
                !(_inventory.TryGetSlot(container.Owner, container.ID, out var slot) &&
                  !slot.StripHidden && (slot.SlotFlags & (SlotFlags.POCKET | SlotFlags.WALLET)) == 0))
            {
                return true;
            }

            target = transform.ParentUid;
            if (!_xformQuery.TryGetComponent(target, out var parentTransform))
                break;

            transform = parentTransform;
        }

        return false;
    }

    private void RefreshJammers()
    {
        _jammers.Clear();
        var query = EntityQueryEnumerator<JamOverwatchOnStuckComponent, StickyComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var jammer, out var sticky, out var transform))
        {
            if (jammer.PinpointerJamRange <= 0 || transform.MapID == MapId.Nullspace ||
                sticky.StuckTo is not { } wearer ||
                !_containers.TryGetContainingContainer((uid, transform), out var container) || container.Owner != wearer)
            {
                continue;
            }

            _jammers.Add((_transform.GetMapCoordinates(uid, transform), jammer.PinpointerJamRange * jammer.PinpointerJamRange));
        }
    }

    private Distance CalculateDistance(Vector2 vec, PinpointerComponent pinpointer)
    {
        var dist = vec.Length();
        if (dist <= pinpointer.ReachedDistance)
            return Distance.Reached;
        else if (dist <= pinpointer.CloseDistance)
            return Distance.Close;
        else if (dist <= pinpointer.MediumDistance)
            return Distance.Medium;
        else
            return Distance.Far;
    }
}
