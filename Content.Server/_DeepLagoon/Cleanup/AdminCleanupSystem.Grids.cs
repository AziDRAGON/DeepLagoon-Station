using System.Linq;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Mapping;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._Mono.GridClaimer;
using Content.Server._NF.GameRule;
using Content.Server._NF.Shuttles.Components;
using Content.Server.GameTicking;
using Content.Server.Shuttles.Systems;
using Content.Server.Shuttles.Components;
using Content.Server.Spawners.Components;
using Content.Server.Station.Systems;
using Content.Server.Warps;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Maps;
using Content.Shared.Shuttles.Components;
using Content.Shared.Station.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Map.Components;

namespace Content.Server._DeepLagoon.Cleanup;

public sealed partial class AdminCleanupSystem
{
    [Dependency] private MapSystem _maps = default!;
    [Dependency] private StationSystem _stations = default!;
    [Dependency] private DockingSystem _docking = default!;
    private readonly HashSet<EntityUid> _initialGrids = [];
    private readonly HashSet<string> _initialSources = new(StringComparer.OrdinalIgnoreCase);
    private static string SourcePath(string source) => source.Replace('\\', '/').Trim().TrimStart('/');
    private string GridSource(EntityUid uid) => TryComp<GridMapSourceComponent>(uid, out var source) ? SourcePath(source.Source) : "";
    private static string Canon(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    private void InitializeGridProtection()
    {
        SubscribeLocalEvent<PostGameMapLoad>(ev =>
        {
            if (_ticker.RunLevel == GameRunLevel.InRound) return;
            foreach (var grid in ev.Grids) _initialGrids.Add(grid);
            _initialSources.Add(SourcePath(ev.GameMap.MapPath.ToString()));
        });
    }

    private bool PlayerShipTrace(EntityUid grid) => HasComp<ShipOwnershipComponent>(grid) || HasComp<ParkingShuttleComponent>(grid) ||
        HasComp<RecoveryShipOwnerComponent>(grid) || HasComp<ShuttleDeedComponent>(grid);

    private void Keep(Operation job, EntityUid grid, string reason, bool source = false)
    {
        if (!Exists(grid) || !HasComp<MapGridComponent>(grid)) return;
        job.KeptGrids.TryAdd(grid, reason);
        if (source && !PlayerShipTrace(grid) && GridSource(grid) is { Length: > 0 } path) job.KeptSources.Add(path);
    }

    private void KeepAt(Operation job, EntityUid entity, string reason)
    {
        if (!TryComp<TransformComponent>(entity, out var x)) return;
        if (x.GridUid is { } grid) Keep(job, grid, reason, true);
        else if (x.MapUid != null && _maps.TryFindGridAt(_transform.ToMapCoordinates(x.Coordinates), out var spatialGrid, out _)) Keep(job, spatialGrid, reason, true);
    }

    private void RefreshGridProtection(Operation job)
    {
        foreach (var grid in _initialGrids) Keep(job, grid, "round_start_game_map", true);
        foreach (var source in _initialSources) job.KeptSources.Add(source);
        if (!job.GridCatalogLoaded)
        {
            foreach (var map in _prototypes.EnumeratePrototypes<GameMapPrototype>()) job.KeptSources.Add(SourcePath(map.MapPath.ToString()));
            foreach (var poi in _prototypes.EnumeratePrototypes<PointOfInterestPrototype>()) job.KeptSources.Add(SourcePath(poi.GridPath.ToString()));
            job.GridCatalogLoaded = true;
        }
        foreach (var grid in _manualKeep) Keep(job, grid, "administrator_exclusion");
        var explicitProtection = AllEntityQuery<AdminCleanupProtectedComponent>();
        while (explicitProtection.MoveNext(out var uid, out _)) KeepAt(job, uid, "explicit_map_protection");
        var stations = AllEntityQuery<StationDataComponent>();
        while (stations.MoveNext(out _, out var data)) foreach (var grid in data.Grids)
            if (!PlayerShipTrace(grid)) Keep(job, grid, "station", true);
        var spawns = AllEntityQuery<SpawnPointComponent>();
        while (spawns.MoveNext(out var uid, out _))
            if (job.Mode != Mode.ParkShips || !TryComp<TransformComponent>(uid, out var x) || x.GridUid is not { } grid || !PlayerShipTrace(grid)) KeepAt(job, uid, "spawn_point");
        var containerSpawns = AllEntityQuery<ContainerSpawnPointComponent>();
        while (containerSpawns.MoveNext(out var uid, out _))
            if (job.Mode != Mode.ParkShips || !TryComp<TransformComponent>(uid, out var x) || x.GridUid is not { } grid || !PlayerShipTrace(grid)) KeepAt(job, uid, "container_spawn");
        var consoles = AllEntityQuery<ParkingConsoleComponent>();
        while (consoles.MoveNext(out var uid, out _)) KeepAt(job, uid, "parking_console");
        var warps = AllEntityQuery<WarpPointComponent>();
        while (warps.MoveNext(out var uid, out _))
            if (!TryComp<TransformComponent>(uid, out var x) || x.GridUid is not { } grid || !PlayerShipTrace(grid)) KeepAt(job, uid, "warp_point");
        var rules = AllEntityQuery<RuleGridsComponent>();
        while (rules.MoveNext(out _, out var rule)) foreach (var grid in rule.MapGrids) Keep(job, grid, "game_rule", true);
        if (job.Mode == Mode.Grids)
        {
            var deeds = AllEntityQuery<ShuttleDeedComponent>();
            while (deeds.MoveNext(out _, out var deed)) if (deed.ShuttleUid is { } grid) Keep(job, grid, "shuttle_deed_reference");
        }
        var grids = AllEntityQuery<MapGridComponent, TransformComponent, MetaDataComponent>();
        while (grids.MoveNext(out var uid, out _, out var x, out var meta))
        {
            if (job.Mode == Mode.Grids && PlayerShipTrace(uid)) Keep(job, uid, "player_ship_including_offline_owner");
            if (TryComp<ClaimableGridComponent>(uid, out var claim) && claim.Claimed) Keep(job, uid, "claimed_grid");
            if (Canon(meta.EntityName) == "POSTALPHA" || x.MapUid is { } map && Canon(Name(map)) == "POSTALPHA") Keep(job, uid, "Post Alpha", true);
            if (HasComp<MapComponent>(uid) || HasComp<ApartmentProtectedGridComponent>(uid)) Keep(job, uid, "map_or_apartment");
            if (HasComp<AdminCleanupProtectedComponent>(uid)) Keep(job, uid, "explicit_map_protection");
            if (HasComp<Content.Server._Mono.Cleanup.CleanupImmuneComponent>(uid)) Keep(job, uid, "cleanup_immune");
            if (HasComp<Content.Shared.Mobs.Components.MobStateComponent>(uid) || PlayerEvidence(uid)) Keep(job, uid, "grid_root_is_creature_or_player");
            if (HasComp<SpaceJunkExclusionComponent>(uid) || HasComp<ForceAnchorComponent>(uid)) Keep(job, uid, "fixed_POI", true);
            if (!PlayerShipTrace(uid) && HasComp<StationMemberComponent>(uid)) Keep(job, uid, "station_member", true);
            if (FrozenOrRetiring(uid) is { } frozen) Keep(job, uid, frozen);
        }
        grids = AllEntityQuery<MapGridComponent, TransformComponent, MetaDataComponent>();
        while (grids.MoveNext(out var uid, out _, out var x, out _))
        {
            if (GridSource(uid) is { Length: > 0 } source && job.KeptSources.Contains(source)) Keep(job, uid, "preserved_game_map_POI_or_spawn_source");
            var parent = x.ParentUid; var seen = new HashSet<EntityUid>();
            while (Exists(parent) && seen.Add(parent) && !HasComp<MapComponent>(parent))
            {
                if (job.KeptGrids.ContainsKey(parent)) { Keep(job, uid, "inside_preserved_grid"); break; }
                parent = Transform(parent).ParentUid;
            }
        }
    }

    private void SnapshotGrids(Operation job)
    {
        RefreshGridProtection(job);
        foreach (var (key, destination) in ResolveDestinations())
        {
            job.Destinations[key] = destination;
            job.DestinationGrids[key] = Transform(destination).GridUid!.Value;
            job.DestinationStations[key] = _stations.GetOwningStation(destination)!.Value;
        }
        var grids = AllEntityQuery<MapGridComponent>();
        while (grids.MoveNext(out var uid, out _))
        {
            if (job.Mode == Mode.ParkShips && (!HasComp<ShuttleComponent>(uid) || !PlayerShipTrace(uid) || HasComp<NpcDroneCleanupComponent>(uid))) continue;
            job.Scan.Add(uid);
        }
    }

    private string? GridRejection(Operation job, EntityUid grid)
    {
        if (TerminatingOrDeleted(grid) || EntityManager.IsQueuedForDeletion(grid) || _deletion.IsPending(grid)) return "BLOCKED: missing_or_retiring";
        if (job.KeptGrids.TryGetValue(grid, out var reason)) return "KEEP: " + reason;
        if (HasComp<FTLComponent>(grid) || _parking.IsShipyardRepairing(grid)) return "BLOCKED: FTL_or_repair";
        var x = Transform(grid);
        if (x.MapUid == null) return "BLOCKED: nullspace";
        if (HasComp<MapGridComponent>(x.ParentUid) && !HasComp<MapComponent>(x.ParentUid)) return "BLOCKED: nested_grid";
        if (job.Mode == Mode.ParkShips) return null;
        if (HasComp<Content.Server.Worldgen.Components.Debris.OwnedDebrisComponent>(grid) ||
            HasComp<Content.Server._NF.Worldgen.Components.Debris.SpaceDebrisComponent>(grid) || HasComp<SpaceChromiteAsteroidComponent>(grid) || HasComp<NpcDroneCleanupComponent>(grid)) return null;
        return TryComp<GridMapSourceComponent>(grid, out var source) && source.FromContent && source.Source.Length > 0 ? null : "BLOCKED: unknown_grid_provenance";
    }

    private Guid RecordedOwner(EntityUid grid)
    {
        var claims = new HashSet<Guid>();
        if (TryComp<ShipOwnershipComponent>(grid, out var ownership) && ownership.OwnerUserId.UserId != Guid.Empty) claims.Add(ownership.OwnerUserId.UserId);
        if (TryComp<ParkingShuttleComponent>(grid, out var ship) && ship.OwnerAccount != Guid.Empty) claims.Add(ship.OwnerAccount);
        if (TryComp<RecoveryShipOwnerComponent>(grid, out var recovery) && recovery.User != Guid.Empty) claims.Add(recovery.User);
        if (claims.Count > 1) throw new InvalidOperationException("conflicting_recorded_owners");
        return claims.Count == 0 ? Guid.Empty : claims.Single();
    }

    // Missing ownership metadata is not evidence that a ship was abandoned.
    // Only the explicit administrative orphan path may release a blank marker.
    private void CheckOrphan(EntityUid grid)
    {
        if (!TryComp<ShipOwnershipComponent>(grid, out var owner) || owner.OwnerUserId.UserId != Guid.Empty ||
            owner.IsOwnerOnline || owner.LastStatusChangeTime != TimeSpan.Zero ||
            HasComp<ParkingShuttleComponent>(grid) || HasComp<RecoveryShipOwnerComponent>(grid) ||
            HasComp<RecoveryShipIdentityComponent>(grid) || HasComp<ShuttleDeedComponent>(grid) ||
            EntityManager.System<AgeCleanupSystem>().IsKeptGrid(grid))
            throw new InvalidOperationException("unverified_orphan");
        var deeds = AllEntityQuery<ShuttleDeedComponent>();
        while (deeds.MoveNext(out var deed))
            if (deed.ShuttleUid == grid)
                throw new InvalidOperationException("orphan_has_deed");
    }

    private void InspectGrid(Operation job, EntityUid uid)
    {
        if (TerminatingOrDeleted(uid)) { Count(job.Excluded, "missing"); return; }
        var target = MakeTarget(uid); target.Source = GridSource(uid);
        try
        {
            if (GridRejection(job, uid) is { } reason) target.State = reason;
            else
            {
                if (job.Mode == Mode.ParkShips)
                {
                    target.Owner = RecordedOwner(uid); target.DeleteOrphan = target.Owner == Guid.Empty;
                    if (target.DeleteOrphan) CheckOrphan(uid);
                    if (!target.DeleteOrphan)
                    {
                        if (_parking.AdministrativeParkingBlocker(uid) is { } blocker) throw new InvalidOperationException(blocker);
                        target.ShipIdentity = Comp<ParkingShuttleComponent>(uid).Identity;
                    }
                    target.Route = ShipRoute(target);
                    target.State = target.DeleteOrphan ? "READY DELETE ORPHAN" : "READY PARK";
                    if (!target.DeleteOrphan) RequireDestination(job, target.Route);
                }
                else target.Route = ShipRoute(target);
                CheckNestedGrids(uid);
                var occupants = Occupants(uid);
                foreach (var route in occupants.Select(body => PassengerRoute(body, target.Route)).Distinct()) Landing(job, route);
                target.State += $" | occupants={occupants.Count} | route={target.Route}";
            }
        }
        catch (InvalidOperationException ex) { target.State = "BLOCKED: " + ex.Message; }
        if (target.State.StartsWith("KEEP") || target.State.StartsWith("BLOCKED")) Count(job.Excluded, target.State);
        job.Targets.Add(target);
    }

    private bool Aboard(EntityUid uid, EntityUid grid)
    {
        var seen = new HashSet<EntityUid>();
        while (Exists(uid) && seen.Add(uid))
        {
            if (uid == grid) return true;
            if (!TryComp<TransformComponent>(uid, out var x)) return false;
            uid = x.ParentUid;
        }
        return false;
    }

    private void CheckNestedGrids(EntityUid root)
    {
        var grids = AllEntityQuery<MapGridComponent>();
        while (grids.MoveNext(out var uid, out _)) if (uid != root && Aboard(uid, root)) throw new InvalidOperationException("nested_grid_requires_review");
    }

    private void CheckGrid(Operation job, Target target)
    {
        if (TerminatingOrDeleted(target.Uid) || !ReferenceEquals(MetaData(target.Uid), target.Meta)) throw new InvalidOperationException("grid_missing_or_replaced");
        RefreshGridProtection(job);
        if (GridRejection(job, target.Uid) is { } rejection) throw new InvalidOperationException(rejection);
        if (GridSource(target.Uid) != target.Source) throw new InvalidOperationException("grid_source_changed");
        if (job.Mode == Mode.ParkShips)
        {
            if (RecordedOwner(target.Uid) != target.Owner) throw new InvalidOperationException("recorded_owner_changed");
            if (target.DeleteOrphan) CheckOrphan(target.Uid);
            if (!target.DeleteOrphan)
            {
                if (_parking.AdministrativeParkingBlocker(target.Uid) is { } blocker) throw new InvalidOperationException(blocker);
                if (Comp<ParkingShuttleComponent>(target.Uid).Identity != target.ShipIdentity) throw new InvalidOperationException("ship_identity_changed");
            }
            if (ShipRoute(target) != target.Route) throw new InvalidOperationException("ship_route_changed");
        }
        CheckNestedGrids(target.Uid);
    }
}
