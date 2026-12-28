using System.Numerics;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._Mono.Cleanup;
using Content.Server.Construction;
using Content.Server.Construction.Components;
using Content.Server.Storage.Components;
using Content.Shared._Goobstation.Tools;
using Content.Shared.Hands;
using Content.Shared.Item;
using Content.Shared.Mind.Components;
using Content.Shared.Storage;
using Content.Shared.Storage.Components;
using Content.Shared.Tools.Components;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Cleanup;

public sealed partial class AgeCleanupSystem
{
    private bool SalvageEnabled => _configuration.GetCVar(AgeCleanupCVars.DroneSalvageEnabled);
    private TimeSpan DroneLifetime => SalvageEnabled
        ? DroneDelay(_configuration.GetCVar(AgeCleanupCVars.DroneLifetimeSeconds), 900)
        : DebrisLifetime;

    private static TimeSpan DroneDelay(float seconds, int fallback) =>
        TimeSpan.FromSeconds(float.IsFinite(seconds) && seconds > 0 ? Math.Clamp(seconds, 1, 86400) : fallback);

    public long DroneActivityExtensions { get; private set; }
    public long DroneCargoSeparated { get; private set; }
    public long DroneCargoBlocked { get; private set; }
    internal const int MaxEjectionsPerStep = 8;
    private readonly Stack<EntityUid> _droneCheck = new();

    private void InitializeDroneSalvage()
    {
        SubscribeLocalEvent<ConstructionComponent, ConstructionToolUseStartedEvent>((uid, _, _) => OnDismantling(uid));
        SubscribeLocalEvent<ToolComponent, UseToolEvent>(OnSalvageTool);
        SubscribeLocalEvent<ItemComponent, BoundUIOpenedEvent>((uid, _, _) =>
        {
            if (IsCargoContainer(uid)) SalvageActivity(uid);
        });
        SubscribeLocalEvent<StorageComponent, StorageItemClickedEvent>(OnSalvageClick);
        SubscribeLocalEvent<EntityStorageComponent, StorageAfterOpenEvent>(OnSalvageOpen);
        SubscribeLocalEvent<EntityStorageComponent, StorageAfterCloseEvent>(OnSalvageClose);
        SubscribeLocalEvent<ItemComponent, EntParentChangedMessage>(OnLootMoved);
        SubscribeLocalEvent<NpcDroneStockComponent, GotEquippedHandEvent>(OnStockInHand);
        SubscribeLocalEvent<NpcDroneStockComponent, EntGotInsertedIntoContainerMessage>(OnStockStored);
    }

    private void OnSalvageTool(Entity<ToolComponent> tool, ref UseToolEvent args)
    {
        if (args.Target is { } target) OnDismantling(target);
    }

    private void OnDismantling(EntityUid target)
    {
        SalvageActivity(target);
        EntityManager.System<WorldDebrisCleanupSystem>().WreckActivity(target);
    }

    private void OnSalvageClick(Entity<StorageComponent> ent, ref StorageItemClickedEvent args) => SalvageActivity(ent);
    private void OnSalvageOpen(Entity<EntityStorageComponent> ent, ref StorageAfterOpenEvent args) => SalvageActivity(ent);
    private void OnSalvageClose(Entity<EntityStorageComponent> ent, ref StorageAfterCloseEvent args) => SalvageActivity(ent);

    internal void SalvageActivity(EntityUid target)
    {
        if (!TryComp(target, out TransformComponent? x) || x.GridUid is not { } grid ||
            !TryComp<AgeCleanupComponent>(grid, out var age) || !IsDroneTimer(age.Kind) ||
            !SalvageEnabled || MetaData(grid).EntityPaused)
            return;
        if (ExtendDroneDeadline(age)) DroneActivityExtensions++;
    }

    private bool ExtendDroneDeadline(AgeCleanupComponent age)
    {
        var until = _clock.CurTime + DroneDelay(_configuration.GetCVar(AgeCleanupCVars.DroneActivitySeconds), 300);
        age.ActivityUntil = until;
        if (age.Due >= until) return false;
        age.Due = until;
        return true;
    }

    private bool IsCargoContainer(EntityUid uid) => HasComp<StorageComponent>(uid) || HasComp<EntityStorageComponent>(uid);

    private void OnLootMoved(Entity<ItemComponent> ent, ref EntParentChangedMessage args)
    {
        // At GotEquippedHand the item may already be on another grid. Capture
        // the source here. Neither a split nor a change of position is a pickup.
        if (args.OldParent is not { } old || !old.IsValid() ||
            !TryComp(old, out TransformComponent? previous) || previous.GridUid is not { } grid ||
            !(HasComp<NpcDroneCleanupComponent>(grid) || HasComp<WorldDebrisCleanupComponent>(grid)) || TerminatingOrDeleted(old) ||
            MetaData(ent).EntityLifeStage != EntityLifeStage.MapInitialized)
            return;
        var parent = args.Transform.ParentUid;
        if (HasComp<ActorComponent>(parent) || HasComp<MindContainerComponent>(parent) ||
            IsCargoContainer(parent) || IsCargoContainer(old) && !TerminatingOrDeleted(ent))
        {
            SalvageActivity(old);
            EntityManager.System<WorldDebrisCleanupSystem>().WreckActivity(old);
        }
    }

    private void OnStockInHand(Entity<NpcDroneStockComponent> ent, ref GotEquippedHandEvent args)
    {
        SalvageActivity(args.User);
        ClaimStock(ent);
    }

    private void OnStockStored(EntityUid uid, NpcDroneStockComponent stock, EntGotInsertedIntoContainerMessage args)
    {
        if (stock.Identity == Guid.Empty || MetaData(uid).EntityLifeStage != EntityLifeStage.MapInitialized ||
            MetaData(uid).EntityPaused)
            return;
        var owner = args.Container.Owner;
        // Cold loading and machine internals do not constitute a player deposit.
        if (HasComp<ActorComponent>(owner) || HasComp<MindContainerComponent>(owner) ||
            IsCargoContainer(owner) && (!TryComp<NpcDroneStockComponent>(owner, out var container) ||
                container.Identity != stock.Identity))
            ClaimStock(uid);
    }

    private void ClaimStock(EntityUid root)
    {
        var pending = new Stack<EntityUid>();
        pending.Push(root);
        while (pending.TryPop(out var uid))
        {
            if (TryComp<NpcDroneStockComponent>(uid, out var stock))
                stock.Identity = Guid.Empty;
            var children = Transform(uid).ChildEnumerator;
            while (children.MoveNext(out var child))
                pending.Push(child);
        }
    }

    // Only the code that actually produced an item can vouch for it. Never
    // classify a cable, plate or machine part by name or by its current floor.
    internal void InheritDroneStock(EntityUid source, EntityUid product)
    {
        if (!TryComp<NpcDroneStockComponent>(source, out var stock) || stock.Identity == Guid.Empty ||
            TerminatingOrDeleted(product) || !HasComp<ItemComponent>(product) ||
            Transform(source).GridUid is not { } grid || !TryComp<NpcDroneCleanupComponent>(grid, out var drone) ||
            drone.StockIdentity != stock.Identity || _containers.IsEntityOrParentInContainer(product))
            return;
        EnsureComp<NpcDroneStockComponent>(product).Identity = stock.Identity;
    }

    // The automatic queue and F7 use ScanCargo incrementally. This read-only
    // helper is for explicit one-off diagnostics of a single known drone.
    internal bool CanScheduleDroneCleanup(EntityUid uid)
    {
        if (!SalvageEnabled) return CanContinueDroneCleanup(uid, true);
        if (!CanContinueDroneCleanup(uid, false)) return false;
        var scan = new GridCargoScan();
        var debris = EntityManager.System<WorldDebrisCleanupSystem>();
        while (debris.ScanCargo(uid, true, scan, long.MaxValue) == CargoScanResult.Pending) { }
        return scan.Result == CargoScanResult.Ready;
    }

    // Called only for a new replacement produced by a damage threshold. Never infer
    // ownership from a frame already on the hull, or tag its contents recursively.
    internal void InheritDroneWreckage(EntityUid source, EntityUid product)
    {
        if (!TryComp<NpcDroneStockComponent>(source, out var stock) || stock.Identity == Guid.Empty ||
            TerminatingOrDeleted(product) || HasComp<NpcDroneStockComponent>(product) ||
            MetaData(product).EntityPrototype?.ID is not ("Girder" or "GrilleBroken" or "MachineFrame" or
                "UnfinishedMachineFrame" or "MachineFrame2x2" or "UnfinishedMachineFrame2x2" or "GeneratorRTGDamaged"))
            return;

        var old = Transform(source);
        var replacement = Transform(product);
        if (!old.Anchored || old.GridUid is not { } grid || old.ParentUid != grid ||
            !replacement.Anchored || replacement.ParentUid != grid || replacement.GridUid != grid ||
            !TryComp<NpcDroneCleanupComponent>(grid, out var drone) || !drone.StructuresRegistered ||
            drone.StockIdentity != stock.Identity || _containers.IsEntityOrParentInContainer(product))
            return;

        EnsureComp<NpcDroneStockComponent>(product).Identity = stock.Identity;
    }

    // Only the branch that is about to be consumed needs a fresh deletion check.
    private bool InspectDroneCargo(EntityUid root, NpcDroneCleanupComponent drone, EntityUid? branch)
    {
        _droneCheck.Clear();
        _droneCheck.Push(branch ?? root);
        while (_droneCheck.TryPop(out var uid))
        {
            if (!InspectDroneMember(root, drone, uid, out var foreign) || foreign) return false;
            var children = Transform(uid).ChildEnumerator;
            while (children.MoveNext(out var child)) _droneCheck.Push(child);
        }
        return true;
    }

    internal bool InspectDroneMember(EntityUid root, NpcDroneCleanupComponent drone, EntityUid uid, out bool foreign)
    {
        foreign = false;
        var cleanup = EntityManager.System<AdminCleanupSystem>();
        if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) ||
            HasComp<AdminCleanupProtectedComponent>(uid) || HasComp<CleanupImmuneComponent>(uid) ||
            EntityManager.System<CargoProtectionSystem>().IsProtected(uid) ||
            EntityManager.System<PersonalStorageSystem>().IsReserved(uid) ||
            HasComp<ApartmentElevatorReservedComponent>(uid) || cleanup.PlayerEvidence(uid))
            return false;
        var x = Transform(uid);
        var cargo = uid != root && (cleanup.FloorKind(uid) || HasComp<Content.Server.Destructible.DestructibleComponent>(uid));
        if (cargo && (MetaData(uid).EntityPaused || HasPlayerTow(uid))) return false;
        foreign = (cargo || uid != root && x.Anchored && drone.StructuresRegistered) &&
            (drone.StockIdentity == Guid.Empty || !TryComp<NpcDroneStockComponent>(uid, out var stock) ||
             stock.Identity != drone.StockIdentity);
        return !foreign || !x.Anchored;
    }

    internal bool CanSeparateDroneCargo()
    {
        var seconds = _configuration.GetCVar(AgeCleanupCVars.DroneEjectedSeconds);
        return SalvageEnabled && float.IsFinite(seconds) && seconds > 0;
    }

    internal void RecordDroneSeparation() => DroneCargoSeparated++;
    internal void RecordBlockedDrone(EntityUid grid, bool automatic)
    {
        DroneCargoBlocked++;
        if (!automatic || !TryComp<AgeCleanupComponent>(grid, out var age) || !IsDroneTimer(age.Kind) ||
            !TryComp<TransformComponent>(grid, out var x))
            return;

        age.BlockedChildCount = x.ChildCount;
        age.CargoRetryAt = _clock.CurTime + TimeSpan.FromMinutes(3);
    }

    // Admission only. Keep the salvage deadline, thrust recovery, F7 and all
    // destructive-step checks independent of this delay. Nested changes or
    // equal-size replacements are covered by the bounded retry.
    internal bool DroneCargoRetryDue(EntityUid grid, AgeCleanupComponent age) =>
        age.CargoRetryAt <= _clock.CurTime || age.BlockedChildCount != Transform(grid).ChildCount;

    internal bool TryGetEjectionPoint(EntityUid root, EntityUid map, EntityUid first, out EntityCoordinates result)
    {
        var maps = EntityManager.System<SharedMapSystem>();
        var transforms = EntityManager.System<SharedTransformSystem>();
        var bounds = Comp<MapGridComponent>(root).LocalAABB;
        var at = Transform(first).LocalPosition;
        // Avoid piling several crates on exactly the same point after ejection.
        var shift = (first.Id % 9 - 4) * .55f;
        // Project to the closest free edge. A bounded search cannot traverse
        // a station or force cargo onto a neighbouring ship.
        result = default;
        var best = float.PositiveInfinity;
        for (var margin = 1; margin <= 4; margin++)
        {
            ReadOnlySpan<Vector2> points = [new(bounds.Left - margin, at.Y + shift), new(bounds.Right + margin, at.Y + shift),
                new(at.X + shift, bounds.Bottom - margin), new(at.X + shift, bounds.Top + margin)];
            foreach (var point in points)
            {
                var distance = Vector2.DistanceSquared(at, point);
                if (distance >= best) continue;
                var position = transforms.ToMapCoordinates(new EntityCoordinates(root, point));
                if (maps.TryFindGridAt(position, out _, out _)) continue;
                best = distance;
                result = new EntityCoordinates(map, position.Position);
            }
        }
        return float.IsFinite(best);
    }
}
