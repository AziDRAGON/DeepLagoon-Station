using System.Numerics;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server.Atmos.Components;
using Content.Shared.Maps;
using Content.Shared.Physics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.Performance;

public sealed partial class StagedMapDeletionSystem
{
    [Dependency] private TurfSystem _cargoTurf = default!;

    public long CargoReturned { get; private set; }
    public long CargoNotReturned { get; private set; }
    public int CargoInTransit { get; private set; }
    public long CargoNodesInspected { get; private set; }

    private readonly record struct CargoMove(EntityUid Item, EntityUid Map, EntityCoordinates Original, Tile Tile);

    private sealed class CargoTransaction
    {
        public readonly GridCargoScan Scan = new();
        public readonly Queue<CargoMove> Pending = new();
        public readonly List<EntityUid> Live = new();
        public int Released;
        public bool Cancelling;
    }

    private void YieldCargoTurn(Removal removal)
    {
        var node = _roots[removal.Root];
        node.List!.Remove(node);
        MakeReady(node);
    }

    private void DeferOrCancelCargo(Removal removal, string reason)
    {
        // Waiting for a pilot to leave with a partially separated shipment
        // would strand that shipment indefinitely. Resolve it before retry.
        if (removal.Cargo is { Pending.Count: > 0 })
        {
            _lanes[(int)removal.Kind].Block(reason.Split(':', 2)[0]);
            CancelAutomaticRemoval(removal);
        }
        else
            Defer(removal, reason);
    }

    private bool PrepareCargo(Removal removal, long deadline, out bool pause)
    {
        pause = false;
        var grid = removal.Root;
        var drone = removal.DefeatedDrone;
        var age = EntityManager.System<AgeCleanupSystem>();
        var debris = EntityManager.System<WorldDebrisCleanupSystem>();
        var x = Transform(grid);
        var work = removal.Cargo ??= new CargoTransaction();
        var scan = work.Scan;
        // A ready plan is reusable only for the same map and provenance.
        // Checking these fields does not start a second traversal.
        if (scan.Result == CargoScanResult.Ready &&
            debris.ScanCargo(grid, drone, scan, deadline) != CargoScanResult.Ready) return false;
        if (scan.Result == CargoScanResult.Pending)
        {
            var before = scan.Visited;
            var result = debris.ScanCargo(grid, drone, scan, deadline);
            CargoNodesInspected += scan.Visited - before;
            if (result == CargoScanResult.Blocked ||
                result == CargoScanResult.Ready && removal.ApprovedCargo is { } approved && !approved.SameCargo(scan))
            {
                if (drone) age.RecordBlockedDrone(grid, removal.ManagerTimer == null);
                else if (TryComp<WorldDebrisCleanupComponent>(grid, out var state)) state.Blocked = "protected_cargo";
                return false;
            }
            if (result == CargoScanResult.Pending || Stopwatch.GetTimestamp() >= deadline)
            {
                pause = true;
                return true;
            }
        }

        if (scan.Releases.Count == work.Released) return true;
        if (x.MapUid is not { } map || !TryComp<MapComponent>(map, out var world) || !world.MapInitialized ||
            TryComp<MapAtmosphereComponent>(map, out var atmosphere) && !atmosphere.Space ||
            !TryComp<MapGridComponent>(grid, out var mapGrid)) return false;

        var cargo = EntityManager.System<DroneEjectedCargoSystem>();
        var protection = EntityManager.System<CargoProtectionSystem>();
        for (var i = 0; work.Released < scan.Releases.Count && i < AgeCleanupSystem.MaxEjectionsPerStep; i++)
        {
            if (i > 0 && Stopwatch.GetTimestamp() >= deadline) break;
            var uid = scan.Releases[work.Released];
            work.Live.Clear();
            if (removal.NewCargo || !TryComp(uid, out TransformComponent? item) || item.ParentUid != grid ||
                item.Anchored || item.MapUid != map || x.MapUid != map ||
                (drone ? !age.CanSeparateDroneCargo() || !age.CanContinueDroneCleanup(grid, false, removal.ManagerTimer) :
                    !debris.CanContinue(grid, managerTimer: removal.ManagerTimer) ||
                    !EntityManager.System<LooseItemCleanupSystem>().CanEjectRoot(uid)) ||
                !cargo.ManagerCargoSafe(uid, work.Live, ordinary: !drone) || !debris.MatchesBranch(scan, uid, work.Live) ||
                !age.TryGetEjectionPoint(grid, map, uid, out var destination))
            {
                if (!drone && TryComp<WorldDebrisCleanupComponent>(grid, out var state)) state.Blocked = "cannot_separate";
                return false;
            }

            // Journal before invoking callbacks. A throwing or re-entrant move
            // may have actually placed the bag on the map before returning.
            var original = item.Coordinates;
            var tile = _maps.GetTileRef(grid, mapGrid, original).Tile;
            work.Pending.Enqueue(new(uid, map, original, tile));
            CargoInTransit++;
            protection.Begin(uid);
            if (!protection.IsProtected(uid)) return false;
            _transform.SetCoordinates(uid, destination);
            if (item.ParentUid != map || item.GridUid != null) return false;
            if (drone) age.RecordDroneSeparation();
            else debris.RecordSeparation();
            work.Released++;
            pause = true;
            if (removal.NewCargo) return false;
        }
        // Never dismantle a hull in the same step as a transfer. In particular
        // the next step revalidates occupants, incoming flights and new cargo.
        return true;
    }

    private bool SettleCargo(Removal removal, long deadline, bool completed)
    {
        if (removal.Cargo is not { } work || work.Pending.Count == 0) return true;
        var protection = EntityManager.System<CargoProtectionSystem>();
        for (var i = 0; i < AgeCleanupSystem.MaxEjectionsPerStep && work.Pending.TryPeek(out var move); i++)
        {
            if (i > 0 && Stopwatch.GetTimestamp() >= deadline) break;
            try
            {
                if (!TerminatingOrDeleted(move.Item))
                {
                    if (completed || removal.Branches != 0 || !protection.IsUntouched(move.Item))
                        protection.Finish(move.Item, removal.DefeatedDrone);
                    else if (TryReturnCargo(removal.Root, move))
                    {
                        protection.Release(move.Item);
                        CargoReturned++;
                    }
                    else
                    {
                        protection.Keep(move.Item);
                        CargoNotReturned++;
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning($"Cannot settle cargo {move.Item} from {removal.Root}: {ex.Message}");
                if (!TerminatingOrDeleted(move.Item))
                {
                    protection.Keep(move.Item);
                    CargoNotReturned++;
                }
            }
            work.Pending.Dequeue();
            CargoInTransit--;
        }
        if (work.Pending.Count == 0) return true;
        YieldCargoTurn(removal);
        return false;
    }

    private bool TryReturnCargo(EntityUid grid, CargoMove move)
    {
        if (TerminatingOrDeleted(grid) || EntityManager.IsQueuedForDeletion(grid) ||
            !TryComp<MapGridComponent>(grid, out var mapGrid) || !TryComp<TransformComponent>(grid, out var hull) ||
            hull.MapUid != move.Map || hull.ParentUid != move.Map || MetaData(grid).EntityPaused ||
            !TryComp<TransformComponent>(move.Item, out var item) || item.MapUid != move.Map ||
            item.Anchored || MetaData(move.Item).EntityPaused || EntityManager.IsQueuedForDeletion(move.Item))
            return false;
        // A callback may have rejected the outward move before changing parent.
        if (item.ParentUid == grid && item.Coordinates.Equals(move.Original)) return true;
        if (item.ParentUid != move.Map || item.GridUid != null || move.Tile.IsEmpty ||
            EntityManager.System<SpaceChunks.SpaceChunkSystem>().IsRetiring(grid)) return false;
        var tile = _maps.GetTileRef(grid, mapGrid, move.Original);
        var target = _transform.ToMapCoordinates(move.Original);
        var distance = Vector2.DistanceSquared(target.Position, _transform.GetWorldPosition(item));
        if (!float.IsFinite(distance) || distance > 128f * 128f ||
            !tile.Tile.Equals(move.Tile) || _cargoTurf.IsSpace(tile) || _cargoTurf.IsTileBlocked(tile, CollisionGroup.Impassable) ||
            !_maps.TryFindGridAt(target, out var currentGrid, out _) || currentGrid != grid)
            return false;
        _transform.SetCoordinates(move.Item, move.Original);
        return item.ParentUid == grid && item.GridUid == grid && item.Coordinates.Equals(move.Original);
    }
}
