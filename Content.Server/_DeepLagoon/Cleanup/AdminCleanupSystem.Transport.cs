using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._NF.GameRule.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Station.Components;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared._Mono.Company;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Roles;
using Content.Shared.Roles.Jobs;
using Content.Shared.Ghost;
using Content.Shared.Physics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;

namespace Content.Server._DeepLagoon.Cleanup;

public sealed partial class AdminCleanupSystem
{
    [Dependency] private SharedJobSystem _roles = default!;
    [Dependency] private AtmosphereSystem _atmosphere = default!;
    private readonly Dictionary<string, EntityUid> _destinationOverrides = [];

    private string? CompanyRoute(string? company) => Canon(company ?? "") switch
    {
        "TSF" or "TSFMC" or "TSFCIVILIAN" or "TSFHIGHCOMM" => "tsfmc",
        "MMC" => "mmc",
        "PDV" or "PDVCIVILIAN" or "PDVHIGHCOMM" => "pdv",
        "UNDERGROUND" or "BLACKMARKET" or "SYNDICATE" or "PIRATE" => "criminal",
        "" or "NONE" => null,
        _ => "civilian",
    };

    private string JobRoute(JobPrototype job) => new[] { "FUGITIVE", "GODFATHER", "PIRATE", "SYNDICATE" }.Any(prefix => Canon(job.ID).StartsWith(prefix, StringComparison.Ordinal))
        ? "criminal" : CompanyRoute(job.AssignedCompany.Id) ?? "civilian";

    private string? CharacterRoute(EntityUid body)
    {
        EntityUid? mind = TryComp<MindContainerComponent>(body, out var container) && container.HasMind ? container.Mind : _bodyMinds.TryGetValue(body, out var ownerMind) ? ownerMind : null;
        if (mind is { } uid && _roles.MindTryGetJob(uid, out var job))
        {
            if (new[] { "FUGITIVE", "GODFATHER", "PIRATE", "SYNDICATE" }.Any(prefix => Canon(job.ID).StartsWith(prefix, StringComparison.Ordinal))) return "criminal";
            if (CompanyRoute(job.AssignedCompany.Id) is { } route) return route;
        }
        return TryComp<CompanyComponent>(body, out var company) ? CompanyRoute(company.CompanyName.Id) : null;
    }

    private string ShipRoute(Target target)
    {
        var ship = CompOrNull<ParkingShuttleComponent>(target.Uid);
        var profile = ship?.ParkingProfile ?? 0;
        if (profile <= 0 && TryComp<RecoveryShipOwnerComponent>(target.Uid, out var recovery)) profile = recovery.Profile;
        if (target.Owner != Guid.Empty)
        {
            var routes = _playerReferences.Where(uid => TryComp<Content.Server._NF.Bank.BankCharacterComponent>(uid, out var bank) && bank.User == target.Owner && bank.Profile == profile)
                .Select(CharacterRoute).OfType<string>().Distinct().ToArray();
            if (routes.Length > 1) throw new InvalidOperationException("conflicting_owner_factions");
            if (routes.Length == 1) return routes[0];
        }
        return CompanyRoute(ship?.OriginFaction) ?? (TryComp<CompanyComponent>(target.Uid, out var company) ? CompanyRoute(company.CompanyName.Id) : null) ?? "civilian";
    }

    private string PassengerRoute(EntityUid body, string fallback)
    {
        if (CharacterRoute(body) is { } character) return character;
        if (TryComp<Content.Shared.NPC.Components.NpcFactionMemberComponent>(body, out var faction))
        {
            var routes = faction.Factions.Select(f => Canon(f.Id) switch
            {
                "TSF" or "TSFMC" or "TSFMCTURRET" => "tsfmc",
                "MMC" => "mmc",
                "PDV" => "pdv",
                "PIRATENF" or "SYNDICATENF" or "SYNDICATE" => "criminal",
                _ => null,
            }).OfType<string>().Distinct().ToArray();
            if (routes.Length > 1) throw new InvalidOperationException("conflicting_passenger_factions");
            if (routes.Length == 1) return routes[0];
        }
        if (!PlayerEvidence(body) && HasComp<MobStateComponent>(body) && HostileOrUnknown(body) is { } reason && !reason.StartsWith("unknown"))
            throw new InvalidOperationException($"hostile_NPC_without_safe_faction_destination_{GetNetEntity(body)}");
        return fallback;
    }

    private string? ConsoleRoute(EntityUid console)
    {
        var grid = Transform(console).GridUid;
        var station = _stations.GetOwningStation(console);
        foreach (var uid in new EntityUid?[] { console, grid, station })
        {
            if (uid is not { } entity) continue;
            if (HasComp<SyndicateFOBComponent>(entity)) return "criminal";
            if (TryComp<CompanyComponent>(entity, out var company) && CompanyRoute(company.CompanyName.Id) is { } route) return route;
        }
        if (station is not { } stationUid || !TryComp<StationJobsComponent>(stationUid, out var jobs)) return null;
        var routes = jobs.JobList.Keys.Concat(jobs.SetupAvailableJobs == null ? Enumerable.Empty<Robust.Shared.Prototypes.ProtoId<JobPrototype>>() : jobs.SetupAvailableJobs.Keys).Distinct()
            .Select(id => _prototypes.TryIndex(id, out var job) ? JobRoute(job) : null).OfType<string>().Distinct().ToArray();
        return routes.Length == 1 ? routes[0] : null;
    }

    private Dictionary<string, EntityUid> ResolveDestinations()
    {
        var groups = new Dictionary<string, List<EntityUid>>();
        var consoles = AllEntityQuery<ParkingConsoleComponent>();
        while (consoles.MoveNext(out var uid, out _))
        {
            if (TerminatingOrDeleted(uid) || FrozenOrRetiring(uid) != null || Transform(uid).GridUid == null || _stations.GetOwningStation(uid) == null) continue;
            if (ConsoleRoute(uid) is not { } route) continue;
            if (!groups.TryGetValue(route, out var list)) groups[route] = list = [];
            list.Add(uid);
        }
        var result = groups.Where(pair => pair.Value.Count == 1).ToDictionary(pair => pair.Key, pair => pair.Value.Single());
        foreach (var (route, uid) in _destinationOverrides) result[route] = uid;
        return result;
    }

    private void SetDestination(string route, EntityUid uid)
    {
        if (!RouteNames.Contains(route)) throw new ArgumentException("Фракция: " + string.Join(", ", RouteNames));
        if (!HasComp<ParkingConsoleComponent>(uid) || Transform(uid).GridUid == null || FrozenOrRetiring(uid) != null || _stations.GetOwningStation(uid) == null)
            throw new ArgumentException("Нужна активная консоль парковки на станции.");
        _destinationOverrides[route] = uid; _configurationVersion++;
    }

    private string DescribeDestinations()
    {
        var routes = ResolveDestinations();
        var result = string.Join("\n", RouteNames.Select(route => routes.TryGetValue(route, out var console) ? $"{route}: {GetNetEntity(console)} {Name(console)}" : $"{route}: не определено или несколько консолей; dlcleanup destination {route} <netEntity>"));
        var consoles = AllEntityQuery<ParkingConsoleComponent>();
        var inventory = new List<string>();
        while (consoles.MoveNext(out var uid, out _)) if (!TerminatingOrDeleted(uid)) inventory.Add($"{GetNetEntity(uid)} {Name(uid)} | route={ConsoleRoute(uid) ?? "unknown"} | station={_stations.GetOwningStation(uid)}");
        return result + "\nВсе консоли:\n" + string.Join("\n", inventory.Take(100));
    }

    private EntityUid RequireDestination(Operation job, string route)
    {
        if (!job.Destinations.TryGetValue(route, out var console) || TerminatingOrDeleted(console) || !HasComp<ParkingConsoleComponent>(console) || FrozenOrRetiring(console) != null ||
            Transform(console).GridUid is not { } grid || !job.KeptGrids.ContainsKey(grid) || grid != job.DestinationGrids[route] || _stations.GetOwningStation(console) != job.DestinationStations[route])
            throw new InvalidOperationException($"destination_{route}_missing_or_changed; задайте dlcleanup destination {route} <netEntity> и сформируйте preview заново");
        return console;
    }

    private EntityCoordinates Landing(Operation job, string route)
    {
        var console = RequireDestination(job, route); var x = Transform(console);
        if (x.GridUid is not { } grid || x.MapUid is not { } map || !TryComp<MapGridComponent>(grid, out var gridComp)) throw new InvalidOperationException("invalid_destination_grid");
        var origin = _transform.GetMoverCoordinates(console);
        if (origin.EntityId != grid) throw new InvalidOperationException("invalid_console_coordinates");
        foreach (var radius in new[] { 4f, 8f, 16f })
        {
            EntityCoordinates? result = null; var best = float.PositiveInfinity;
            foreach (var tile in _maps.GetLocalTilesIntersecting(grid, gridComp, new Circle(origin.Position, radius)))
            {
                var centre = _turf.GetTileCenter(tile); var distance = Vector2.DistanceSquared(centre.Position, origin.Position);
                if (distance < .75f * .75f || distance > radius * radius || distance >= best || tile.Tile.IsEmpty || _turf.IsSpace(tile) ||
                    _turf.IsTileBlocked(tile, CollisionGroup.MobMask) || !_atmosphere.IsTileMixtureProbablySafe(grid, (map, null), tile.GridIndices)) continue;
                best = distance; result = centre;
            }
            if (result is { } coordinates) return coordinates;
        }
        throw new InvalidOperationException($"no_safe_landing_within_16m_of_{route}_{GetNetEntity(console)}");
    }

    private List<EntityUid> Occupants(EntityUid grid)
    {
        var result = new HashSet<EntityUid>();
        var mobs = AllEntityQuery<MobStateComponent>();
        while (mobs.MoveNext(out var uid, out _)) if (uid != grid && !TerminatingOrDeleted(uid) && Aboard(uid, grid)) result.Add(uid);
        foreach (var uid in _playerReferences) if (uid != grid && !TerminatingOrDeleted(uid) && Aboard(uid, grid)) result.Add(uid);
        var ghosts = AllEntityQuery<GhostComponent>();
        while (ghosts.MoveNext(out var uid, out _)) if (uid != grid && !TerminatingOrDeleted(uid) && Aboard(uid, grid)) result.Add(uid);
        return result.ToList();
    }

    private void StepGrid(Operation job)
    {
        if (job.CurrentGrid == null)
        {
            if (PendingDeletions(job) > 0) { job.Detail = "Ожидается штатное порционное удаление предыдущего грида"; return; }
            while (job.ApplyIndex < job.Targets.Count && !job.Targets[job.ApplyIndex].State.StartsWith("READY")) job.ApplyIndex++;
            if (job.ApplyIndex >= job.Targets.Count) { Complete(job); return; }
            job.CurrentGrid = job.Targets[job.ApplyIndex++]; job.GridStarted = _clock.RealTime; job.EvacuationPasses = 0;
        }
        var target = job.CurrentGrid;
        try
        {
            CheckGrid(job, target);
            if (_clock.RealTime - job.GridStarted > TimeSpan.FromMinutes(3)) throw new InvalidOperationException("evacuation_timeout_grid_retained");
            if (job.Passengers.Count == 0)
            {
                var occupants = Occupants(target.Uid);
                foreach (var route in occupants.Select(uid => PassengerRoute(uid, target.Route)).Distinct()) Landing(job, route);
                foreach (var uid in occupants) job.Passengers.Enqueue(uid);
                if (occupants.Count > 0 && ++job.EvacuationPasses > 30) throw new InvalidOperationException("occupants_keep_boarding_grid_retained");
            }
            var start = System.Diagnostics.Stopwatch.GetTimestamp(); var moved = 0;
            while (job.Passengers.TryDequeue(out var passenger))
            {
                if (!Exists(passenger) || !Aboard(passenger, target.Uid)) continue;
                var route = PassengerRoute(passenger, target.Route); var landing = Landing(job, route);
                _parking.MoveForAdministrativeCleanup(passenger, landing);
                if (Aboard(passenger, target.Uid) || Transform(passenger).GridUid != landing.EntityId) throw new InvalidOperationException("passenger_teleport_failed");
                target.Moved++; job.Moved++; moved++;
                Audit(job, $"evacuated {GetNetEntity(passenger)} to {route}");
                if (moved >= 8 || System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 3) break;
            }
            if (job.Passengers.Count > 0 || Occupants(target.Uid).Count > 0) { target.State = "EVACUATING"; return; }
            CheckGrid(job, target);
            if (job.Mode == Mode.ParkShips && !target.DeleteOrphan)
            {
                var console = RequireDestination(job, target.Route);
                _parking.ParkForAdministrativeCleanup(target.Uid, _stations.GetOwningStation(console)!.Value);
                target.State = "PARKED"; job.Parked++;
            }
            else
            {
                RetireGrid(job, target); target.State = "DELETE QUEUED";
            }
            Audit(job, $"{target.State} {target.Label}"); job.CurrentGrid = null; job.Passengers.Clear();
        }
        catch (InvalidOperationException ex)
        {
            Skip(job, target, ex.Message); job.CurrentGrid = null; job.Passengers.Clear();
            Audit(job, $"grid retained {target.Label}: {ex.Message}");
        }
    }

    private void RetireGrid(Operation job, Target target)
    {
        CheckGrid(job, target);
        if (Occupants(target.Uid).Count != 0) throw new InvalidOperationException("occupants_still_aboard");
        var previous = Transform(target.Uid).Coordinates; var previousStation = _stations.GetOwningStation(target.Uid);
        var retired = _maps.CreateMap(out var mapId); _maps.SetPaused(mapId, true);
        EnsureComp<ParkingStagingSnapshotComponent>(retired); EnsureComp<ApartmentIsolationComponent>(retired);
        try
        {
            _docking.UndockDocks(target.Uid);
            if (previousStation is { } station) _stations.RemoveGridFromStation(station, target.Uid);
            if (TryComp<PhysicsComponent>(target.Uid, out var body)) { _physics.SetLinearVelocity(target.Uid, Vector2.Zero, body: body); _physics.SetAngularVelocity(target.Uid, 0, body: body); }
            _transform.SetCoordinates(target.Uid, new EntityCoordinates(retired, Vector2.Zero));
            if (Occupants(target.Uid).Count != 0 || job.Mode == Mode.Grids && PlayerShipTrace(target.Uid) || job.Mode == Mode.ParkShips && RecordedOwner(target.Uid) != Guid.Empty)
                throw new InvalidOperationException("occupant_or_owner_appeared_during_isolation");
            if (job.Mode == Mode.ParkShips && target.DeleteOrphan) CheckOrphan(target.Uid);
            _deletion.Queue(retired);
            if (!_deletion.IsPending(retired)) throw new InvalidOperationException("staged_deletion_not_accepted");
            EntityManager.System<Content.Server._NF.Shipyard.Systems.ShipyardSystem>().DetachShuttleFragments(target.Uid);
            if (job.Mode == Mode.ParkShips && target.DeleteOrphan)
                RemComp<ShipOwnershipComponent>(target.Uid);
            target.Retirement = retired;
        }
        catch
        {
            if (!_deletion.IsPending(retired))
            {
                if (Exists(target.Uid) && Transform(target.Uid).MapUid == retired) _transform.SetCoordinates(target.Uid, previous);
                if (previousStation is { } station && Exists(station) && Exists(target.Uid)) _stations.AddGridToStation(station, target.Uid);
                if (Exists(retired) && Transform(retired).ChildCount == 0) QueueDel(retired);
            }
            throw;
        }
    }
}
