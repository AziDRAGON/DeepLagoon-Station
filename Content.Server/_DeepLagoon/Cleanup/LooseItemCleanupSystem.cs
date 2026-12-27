using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.LostFound;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server._DV.Mail.Components;
using Content.Server._Mono.Cleanup;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Body.Organ;
using Content.Shared.Chemistry.Components;
using Content.Shared.Chemistry.Components.SolutionManager;
using Content.Shared.GameTicking;
using Content.Shared.Item;
using Content.Shared.Mind.Components;
using Content.Shared.Stacks;
using Content.Shared.Weapons.Misc;
using Robust.Server.Physics;
using Robust.Shared.Containers;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.Cleanup;

/// <summary>Only moved items get a deadline. RealTime ticks survive same-round cold storage.</summary>
[RegisterComponent]
public sealed partial class LooseItemCleanupComponent : Component
{
    [DataField] public Guid Round;
    [DataField] public long Due;
    [DataField] public bool InSpace;
    [DataField] public bool Loaded;
    public long Scheduled;
}

/// <summary>One deadline floor per recalled ship, including when it later sleeps in space.</summary>
[RegisterComponent]
public sealed partial class LooseItemRecallComponent : Component
{
    [DataField] public Guid Round;
    [DataField] public long Earliest;
}

public sealed partial class LooseItemCleanupSystem : EntitySystem
{
    [Dependency] private IGameTiming _clock = default!;
    [Dependency] private LostFoundBotSystem _lostFound = default!;
    [Dependency] private LostFoundStorageSystem _lostFoundStorage = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private PersonalStorageSystem _personalStorage = default!;
    [Dependency] private SpaceChunkSystem _chunks = default!;
    [Dependency] private AdminCleanupSystem _cleanup = default!;

    private static readonly long Lifetime = TimeSpan.FromHours(6).Ticks;
    private static readonly long Retry = TimeSpan.FromMinutes(1).Ticks;
    private static readonly long UnloadBusyRetry = TimeSpan.FromSeconds(1).Ticks;
    private Guid _round = Guid.NewGuid();
    private readonly SortedSet<(long At, EntityUid Uid)> _checks = new();
    internal int ScheduledCount => _checks.Count;

    internal long FloorDeadline(EntityUid uid, EntityUid grid)
    {
        if (!TryComp<LooseItemCleanupComponent>(uid, out var age) || age.Round != _round || age.InSpace || age.Due <= 0)
            return 0;
        return TryComp<LooseItemRecallComponent>(grid, out var recall) && recall.Round == _round
            ? Math.Max(age.Due, recall.Earliest) : age.Due;
    }

    public override void Initialize()
    {
        base.Initialize();
        InitializeSpaceItems();
        SubscribeLocalEvent<ItemComponent, MoveEvent>(OnMoved);
        SubscribeLocalEvent<ItemComponent, EntGotRemovedFromContainerMessage>(OnRemovedFromContainer);
        SubscribeLocalEvent<LooseItemRecallComponent, PostGridSplitEvent>(OnGridSplit);
        // A contained stack normally has no deadline of its own. A complete
        // merge into it raises only this event, without a container insertion.
        SubscribeLocalEvent<TransformComponent, StackCountChangedEvent>(OnStackChanged);
        SubscribeLocalEvent<LooseItemCleanupComponent, EntGotInsertedIntoContainerMessage>(OnContained);
        SubscribeLocalEvent<LooseItemCleanupComponent, ComponentStartup>(OnStartup);
        SubscribeLocalEvent<LooseItemCleanupComponent, ComponentRemove>((uid, age, _) => Unschedule(uid, age));
        SubscribeLocalEvent<LooseItemCleanupComponent, EntityUnpausedEvent>(OnUnpaused);
        SubscribeLocalEvent<RoundRestartCleanupEvent>(_ =>
        {
            _checks.Clear();
            SpaceScheduled = LoadedScheduled = 0;
            SpaceExpired = LoadedExpired = SpaceProtected = 0;
            _round = Guid.NewGuid();
        });
    }

    internal void OnRecall(EntityUid grid)
    {
        var recall = EnsureComp<LooseItemRecallComponent>(grid);
        recall.Round = _round;
        recall.Earliest = _clock.RealTime.Ticks + Lifetime;
    }

    private void OnMoved(Entity<ItemComponent> item, ref MoveEvent args)
    {
        _lostFound.OnItemMoved(item, ref args);
        // A ship's travel does not change item-local coordinates. Publishing a cold
        // region changes the root's parent from a staging map to the real map.
        if (args.OnlyRotation || !args.OldPosition.EntityId.IsValid() ||
            args.ParentChanged && _chunks.IsStagingMap(args.OldPosition.EntityId))
            return;

        // A map-relative change can be continuous inertial drift. It is neither evidence
        // that generated loot was claimed nor a reason to renew a dropped item's timer.
        if (!args.ParentChanged && args.Component.GridUid == null &&
            args.Component.ParentUid == args.Component.MapUid)
            return;

        // Splitting a grid rebases its loose items before PostGridSplitEvent.
        // The parent and local coordinates change, but the world position does not.
        if (args.ParentChanged && HasComp<MapGridComponent>(args.OldPosition.EntityId) &&
            HasComp<MapGridComponent>(args.NewPosition.EntityId))
        {
            var before = _transform.ToMapCoordinates(args.OldPosition);
            var after = _transform.ToMapCoordinates(args.NewPosition);
            // Allow for float rounding on rotated grids far from the map origin.
            var tolerance = MathF.Max(0.0001f, before.Position.Length() * 3e-7f);
            if (before.InRange(after, tolerance))
                return;
        }

        RecordMovement(item.Owner, args.Component, args.Entity.Comp2);
    }

    private void OnGridSplit(Entity<LooseItemRecallComponent> original, ref PostGridSplitEvent args)
    {
        if (original.Comp.Round != _round || original.Comp.Earliest <= _clock.RealTime.Ticks)
            return;

        var recall = EnsureComp<LooseItemRecallComponent>(args.Grid);
        recall.Round = _round;
        recall.Earliest = original.Comp.Earliest;
    }

    private void OnStackChanged(EntityUid uid, TransformComponent x, StackCountChangedEvent args)
    {
        if (args.NewCount == args.OldCount) return;
        _cleanup.OnManagerStackChanged(uid);
        if (!LiveChange(uid, x)) return;
        if (args.NewCount < args.OldCount)
        {
            _protection.TouchBranch(uid);
            return;
        }
        if (x.ParentUid != x.MapUid && x.ParentUid != x.GridUid)
        {
            Replenished(x.ParentUid);
            return;
        }
        if (_protection.Touch(uid)) return;
        if (_cargo.IsTracked(uid))
        {
            _cargo.RenewStack(uid);
            return;
        }
        if (!TryComp<LooseItemCleanupComponent>(uid, out var age) || age.Round != _round || age.Due <= 0)
            return;
        if (age.InSpace) RenewSpace(uid, age);
        else RecordMovement(uid, x, MetaData(uid));
    }

    private void OnRemovedFromContainer(EntityUid uid, ItemComponent item, EntGotRemovedFromContainerMessage args)
        => RecordMovement(uid, Transform(uid), MetaData(uid));

    internal void ResumeFloor(EntityUid uid, TransformComponent x)
    {
        if (HasComp<ItemComponent>(uid)) RecordMovement(uid, x, MetaData(uid));
    }

    private void RecordMovement(EntityUid uid, TransformComponent xform, MetaDataComponent meta)
    {
        if (meta.EntityLifeStage != EntityLifeStage.MapInitialized || meta.EntityPaused ||
            xform.Anchored || xform.MapUid is not { } map ||
            xform.ParentUid != map && xform.ParentUid != xform.GridUid ||
            (meta.Flags & MetaDataFlags.InContainer) != 0 ||
            _chunks.IsStagingMap(map) || _chunks.IsRetiring(uid) || HasComp<CargoProtectionComponent>(uid))
            return;

        if (xform.GridUid == null)
        {
            TrackEjected(uid);
            return;
        }

        if (!TryComp<LooseItemCleanupComponent>(uid, out var age))
        {
            if (HasComp<OrganComponent>(uid) || HasComp<MailComponent>(uid) || HasComp<CleanupImmuneComponent>(uid))
                return;
            age = EnsureComp<LooseItemCleanupComponent>(uid);
        }

        if (age.InSpace)
            CancelSpace(uid, age);
        age.Round = _round;
        age.Due = _clock.RealTime.Ticks + Lifetime;
        // Motion only extends the deadline. Keep the existing wake-up and check
        // the latest value when it fires instead of enqueuing every physics step.
        Schedule(uid, age, age.Due);
    }

    private void OnContained(EntityUid uid, LooseItemCleanupComponent age, EntGotInsertedIntoContainerMessage args)
    {
        Unschedule(uid, age);
        age.InSpace = age.Loaded = false;
        age.Due = 0;
    }

    private void OnStartup(EntityUid uid, LooseItemCleanupComponent age, ComponentStartup args)
    {
        if (age.Round == _round && age.Due > 0)
            Schedule(uid, age, age.Due);
    }

    private void OnUnpaused(Entity<LooseItemCleanupComponent> item, ref EntityUnpausedEvent args)
    {
        // ChangeMapId raises this before the new map UID is installed. Recheck
        // the published location in Update, never delete from this callback.
        if (item.Comp.Round == _round && item.Comp.Due > 0)
            Schedule(item.Owner, item.Comp, item.Comp.Due);
    }

    private void Unschedule(EntityUid uid, LooseItemCleanupComponent age)
    {
        if (age.Scheduled == 0) return;
        if (_checks.Remove((age.Scheduled, uid)) && age.InSpace)
        {
            SpaceScheduled--;
            if (age.Loaded) LoadedScheduled--;
        }
        age.Scheduled = 0;
    }

    private void Schedule(EntityUid uid, LooseItemCleanupComponent age, long at)
    {
        if (age.Scheduled != 0 && age.Scheduled <= at) return;
        Unschedule(uid, age);
        age.Scheduled = at;
        _checks.Add((at, uid));
        if (age.InSpace)
        {
            SpaceScheduled++;
            if (age.Loaded) LoadedScheduled++;
        }
    }

    public override void Update(float frameTime) => ProcessDue(_clock.RealTime.Ticks);

    internal void ProcessDue(long now)
    {
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < 32 && _checks.Count != 0; i++)
        {
            var next = _checks.Min;
            if (next.At > now || i > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds >= .25)
                return;

            var uid = next.Uid;
            if (!TryComp<LooseItemCleanupComponent>(uid, out var age))
            {
                _checks.Remove(next);
                continue;
            }
            Unschedule(uid, age);
            if (age.Round != _round || age.Due <= 0 ||
                TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid))
                continue;

            var xform = Transform(uid);
            if (HasComp<CargoProtectionComponent>(uid))
            {
                Schedule(uid, age, now + Retry);
                continue;
            }
            if (age.InSpace)
            {
                ProcessSpace(uid, age, xform, now);
                continue;
            }
            if (!HasComp<ItemComponent>(uid) || xform.GridUid is not { } grid)
                continue;
            if (TryComp<LooseItemRecallComponent>(grid, out var recall) && recall.Round == _round)
                age.Due = Math.Max(age.Due, recall.Earliest);

            if (age.Due > now)
                Schedule(uid, age, age.Due);
            else if (!_cargo.IsTracked(uid) && CanDeleteOnFloor(uid, xform) && !_retirement.IsItemRetirementProtected(uid))
            {
                if (ShuttleOwner(grid) is { } owner)
                    UnloadShuttleItem(uid, grid, age, owner, now);
                else
                    Del(uid);
            }
            else
                Schedule(uid, age, now + Retry);
        }
    }

    private NetUserId? ShuttleOwner(EntityUid grid)
    {
        if (TryComp<ShipOwnershipComponent>(grid, out var owner) && owner.OwnerUserId.UserId != Guid.Empty)
            return owner.OwnerUserId;
        if (TryComp<ParkingShuttleComponent>(grid, out var parked) && !parked.Parked && parked.OwnerAccount != Guid.Empty)
            return new NetUserId(parked.OwnerAccount);
        if (TryComp<RecoveryShipOwnerComponent>(grid, out var recovery) && recovery.User != Guid.Empty)
            return new NetUserId(recovery.User);
        return null;
    }

    private void UnloadShuttleItem(EntityUid uid, EntityUid grid, LooseItemCleanupComponent age, NetUserId owner, long now)
    {
        if (_lostFoundStorage.IsCollecting)
        {
            Schedule(uid, age, now + UnloadBusyRetry);
            return;
        }

        var due = age.Due;
        _lostFoundStorage.BeginShuttleCollection(grid, uid, owner, () =>
            FloorDeadline(uid, grid) == due && ShuttleOwner(grid) == owner && !_cargo.IsTracked(uid) &&
            TryComp<TransformComponent>(uid, out var x) && x.GridUid == grid && CanDeleteOnFloor(uid, x));
        // A successful collection removes the timer with the entity.
        Schedule(uid, age, now + Retry);
    }

    private bool CanDeleteOnFloor(EntityUid uid, TransformComponent xform)
    {
        // A loose bag, case or device must never take its contents with it.
        if (xform.Anchored || xform.MapUid is not { } map ||
            xform.ParentUid != map && xform.ParentUid != xform.GridUid ||
            !TryComp<MapComponent>(map, out var world) || !world.MapInitialized ||
            _chunks.IsStagingMap(map) || _chunks.IsRetiring(uid) || _chunks.IsRetiring(xform.ParentUid) ||
            HasComp<OrganComponent>(uid) || HasComp<MailComponent>(uid) || HasComp<MindContainerComponent>(uid) ||
            _personalStorage.IsReserved(uid) || HasComp<ApartmentElevatorReservedComponent>(uid) ||
            HasComp<TetheredComponent>(uid) || TryComp<JointComponent>(uid, out var joint) && joint.JointCount != 0 ||
            TryComp<JointRelayTargetComponent>(uid, out var relay) && relay.Relayed.Count != 0 ||
            _containers.IsEntityOrParentInContainer(uid))
            return false;

        // Even a single steel sheet has a child describing its own chemical
        // composition. Only these leaf records are intrinsic to an item. Every
        // other child (including an installed part or cargo) protects the parent.
        var children = xform.ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            if (!HasComp<ContainedSolutionComponent>(child) || !HasComp<SolutionComponent>(child) ||
                HasComp<ItemComponent>(child) || Transform(child).ChildCount != 0 ||
                HasComp<MindContainerComponent>(child) || _personalStorage.IsReserved(child) ||
                HasComp<ApartmentElevatorReservedComponent>(child))
                return false;
        }

        // Shares map/grid exclusions, player and subtree protections, parking,
        // staged retirement, full-storage and floor checks with admin cleanup.
        return _cleanup.EntityRejection(AdminCleanupSystem.Mode.Floor, uid) == null;
    }
}
