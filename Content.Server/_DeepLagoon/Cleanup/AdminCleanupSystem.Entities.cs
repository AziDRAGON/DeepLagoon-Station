using System.Linq;
using System.Numerics;
using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._Mono.Cleanup;
using Content.Server._NF.Bank;
using Content.Server.Atmos.Components;
using Content.Server.Shuttles.Components;
using Content.Server.Storage.Components;
using Content.Shared._Mono.ShipGuns;
using Content.Shared.Atmos.Piping.Unary.Components;
using Content.Shared.Damage;
using Content.Shared.Ghost;
using Content.Shared.Item;
using Content.Shared.Maps;
using Content.Shared.Mind;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs;
using Content.Shared.Mobs.Components;
using Content.Shared.Movement.Components;
using Content.Shared.NPC.Components;
using Content.Shared.NPC.Prototypes;
using Content.Shared.Projectiles;
using Content.Shared.Storage;
using Content.Shared.Weapons.Ranged.Components;
using Robust.Server.GameObjects;
using Robust.Server.Player;
using Robust.Shared.Containers;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;

namespace Content.Server._DeepLagoon.Cleanup;

public sealed partial class AdminCleanupSystem
{
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private ParkingSystem _parking = default!;
    [Dependency] private StagedMapDeletionSystem _deletion = default!;
    [Dependency] private TurfSystem _turf = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    [Dependency] private PhysicsSystem _physics = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IPlayerManager _players = default!;
    [Dependency] private AgeCleanupSystem _age = default!;
    private readonly HashSet<EntityUid> _playerReferences = [];
    private readonly Dictionary<EntityUid, EntityUid> _bodyMinds = [];
    private readonly HashSet<ProtoId<NpcFactionPrototype>> _playerFactions = [];
    private readonly HashSet<EntityUid> _observedMaps = [];
    private readonly List<(EntityUid Map, Vector2 Position)> _observers = [];

    private void ProtectPlayer(EntityUid? uid)
    {
        if (uid is { } entity && Exists(entity)) _playerReferences.Add(entity);
    }

    private void RefreshPlayerProtection()
    {
        _playerReferences.Clear(); _bodyMinds.Clear(); _playerFactions.Clear(); _observedMaps.Clear(); _observers.Clear();
        var minds = AllEntityQuery<MindComponent>();
        while (minds.MoveNext(out var mindUid, out var mind))
        {
            ProtectPlayer(mind.OwnedEntity); ProtectPlayer(mind.VisitingEntity); ProtectPlayer(mind.LastMob);
            if (mind.OwnedEntity is { } body) _bodyMinds[body] = mindUid;
            if (mind.LastMob is { } last) _bodyMinds.TryAdd(last, mindUid);
            if (mind.OriginalOwnedEntity is { } original) ProtectPlayer(GetEntity(original));
        }
        var actors = AllEntityQuery<ActorComponent>();
        while (actors.MoveNext(out var uid, out _)) ProtectPlayer(uid);
        var containers = AllEntityQuery<MindContainerComponent>();
        while (containers.MoveNext(out var uid, out var mind)) if (mind.HasMind) ProtectPlayer(uid);
        var banks = AllEntityQuery<BankCharacterComponent>();
        while (banks.MoveNext(out var uid, out var bank)) if (bank.User != Guid.Empty) ProtectPlayer(uid);
        var bodies = AllEntityQuery<RecoveryBodyComponent>();
        while (bodies.MoveNext(out var uid, out var body)) if (body.User != Guid.Empty) ProtectPlayer(uid);
        foreach (var uid in _playerReferences) if (TryComp<NpcFactionMemberComponent>(uid, out var faction)) _playerFactions.UnionWith(faction.Factions);
        foreach (var key in new[] { "NanoTrasen", "CC", "TSFMC", "MMC", "PDV", "Syndicate", "Pirate", "SimpleNeutral" })
            if (_prototypes.HasIndex<NpcFactionPrototype>(key)) _playerFactions.Add(key);
        foreach (var session in _players.Sessions)
        {
            if (session.AttachedEntity is { } body) Observe(body);
            foreach (var eye in session.ViewSubscriptions) Observe(eye);
        }
    }

    private void Observe(EntityUid uid)
    {
        if (!TryComp<TransformComponent>(uid, out var x) || x.MapUid is not { } map) return;
        _observedMaps.Add(map); _observers.Add((map, _transform.GetWorldPosition(x)));
    }

    private bool PlayerEvidence(EntityUid uid) => _playerReferences.Contains(uid) || HasComp<ActorComponent>(uid) || HasComp<GhostComponent>(uid) ||
        HasComp<VisitingMindComponent>(uid) || TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind ||
        TryComp<BankCharacterComponent>(uid, out var bank) && bank.User != Guid.Empty ||
        TryComp<RecoveryBodyComponent>(uid, out var body) && body.User != Guid.Empty;

    private string? FrozenOrRetiring(EntityUid uid)
    {
        var seen = new HashSet<EntityUid>();
        while (Exists(uid) && seen.Add(uid))
        {
            if (seen.Count > 64) return "parent_hierarchy_too_deep";
            if (HasComp<AdminCleanupProtectedComponent>(uid) || _manualKeep.Contains(uid)) return "administrator_or_map_exclusion";
            if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) || _deletion.IsPending(uid)) return "retiring";
            if (MetaData(uid).EntityPaused || TryComp<MapComponent>(uid, out var map) && map.MapPaused ||
                TryComp<ParkingShuttleComponent>(uid, out var parked) && parked.Parked ||
                HasComp<ParkingStagingSnapshotComponent>(uid) || HasComp<Content.Shared._DeepLagoon.Apartments.ApartmentIsolationComponent>(uid)) return "frozen_parking_or_isolation";
            if (HasComp<MapGridComponent>(uid) && _parking.IsParkingStagingGrid(uid)) return "parking_operation";
            if (!TryComp<TransformComponent>(uid, out var x)) return "missing_transform";
            if (x.ParentUid == EntityUid.Invalid) return null;
            uid = x.ParentUid;
        }
        return "invalid_hierarchy";
    }

    internal bool FullStorage(EntityUid uid)
    {
        if (TryComp<StorageComponent>(uid, out var storage) && (storage.StoredItems.Count > 0 || storage.Container?.ContainedEntities.Count > 0)) return true;
        if (!(HasComp<StorageComponent>(uid) || HasComp<EntityStorageComponent>(uid)) || !TryComp<ContainerManagerComponent>(uid, out var manager)) return false;
        return _containers.GetAllContainers(uid, manager).Any(c => c.ContainedEntities.Count > 0);
    }

    private string? HostileOrUnknown(EntityUid uid)
    {
        if (HasComp<NpcForcedHostilityComponent>(uid)) return "forced_hostile";
        if (TryComp<FactionExceptionComponent>(uid, out var exceptions) && exceptions.Hostiles.Any(Exists)) return "personal_aggression";
        if (!TryComp<NpcFactionMemberComponent>(uid, out var member) || member.Factions.Count == 0) return "unknown_faction";
        foreach (var faction in member.Factions)
        {
            if (!_prototypes.TryIndex(faction, out var prototype)) return "unknown_faction";
            if (prototype.DefaultHostile || prototype.HostileToPlayerMinds) return "hostile_faction";
        }
        return member.HostileFactions.Any(_playerFactions.Contains) ? "hostile_to_players" : null;
    }

    private bool FloorKind(EntityUid uid) => HasComp<ItemComponent>(uid) || HasComp<ThrusterComponent>(uid) || HasComp<GasCanisterComponent>(uid) ||
        HasComp<ShipGunTypeComponent>(uid) || HasComp<ShipGunClassComponent>(uid) || HasComp<StorageComponent>(uid) || HasComp<EntityStorageComponent>(uid) || HasComp<GunComponent>(uid);

    private string? ObjectLocation(EntityUid uid, bool space)
    {
        var x = Transform(uid);
        if (x.Anchored) return "anchored";
        if (x.MapUid is not { } map || !HasComp<MapComponent>(map)) return "nullspace";
        if (x.ParentUid != map && !(x.GridUid is { } grid && x.ParentUid == grid)) return "attached_to_entity";
        if (_containers.IsEntityOrParentInContainer(uid)) return "inside_container";
        var tile = _turf.GetTileRef(x.Coordinates);
        if (space)
        {
            if (TryComp<MapAtmosphereComponent>(map, out var atmosphere) && !atmosphere.Space) return "not_a_space_map";
            if (tile is { } under && !under.Tile.IsEmpty) return "on_floor";
        }
        else if (x.GridUid == null || tile is not { } floor || floor.Tile.IsEmpty) return "not_on_grid_floor";
        return null;
    }

    internal string? EntityRejection(Mode mode, EntityUid root)
    {
        if (TerminatingOrDeleted(root) || EntityManager.IsQueuedForDeletion(root)) return "missing_or_retiring";
        if (HasComp<MapComponent>(root) || HasComp<MapGridComponent>(root)) return "map_or_grid";
        if (mode == Mode.SleepPaused) return SleepRejection(root, true);
        var frozen = FrozenOrRetiring(root); if (frozen != null) return frozen;
        var x = Transform(root);
        if (x.MapUid == null) return "nullspace";
        if (PlayerEvidence(root)) return "player_or_offline_character";
        if (mode is Mode.DeadNpcs or Mode.PeacefulNpcs or Mode.Cleanbots)
        {
            if (!HasComp<MobStateComponent>(root)) return "not_a_mob";
            if (mode == Mode.DeadNpcs && Comp<MobStateComponent>(root).CurrentState != MobState.Dead) return "living_mob";
            if (mode == Mode.PeacefulNpcs && HostileOrUnknown(root) is { } protection) return protection;
            if (mode == Mode.Cleanbots && !IsCleanbot(root)) return "not_a_cleanbot";
        }
        else
        {
            if (HasComp<MobStateComponent>(root) || HasComp<ProjectileComponent>(root)) return "mob_or_projectile";
            if (mode == Mode.Space && ObjectLocation(root, true) is { } spaceLocation) return spaceLocation;
            if (mode == Mode.Floor && (!FloorKind(root) || ObjectLocation(root, false) != null)) return "not_a_loose_floor_object";
            if (mode == Mode.Aged && AgedRejection(root) is { } aged) return aged;
        }
        return SubtreeRejection(mode, root);
    }

    private string? SubtreeRejection(Mode mode, EntityUid root)
    {
        var pending = new Stack<EntityUid>(); var seen = new HashSet<EntityUid>(); pending.Push(root);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (pending.TryPop(out var uid))
        {
            if (!seen.Add(uid) || !Exists(uid)) continue;
            if (seen.Count > 8192 || seen.Count % 64 == 0 && System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds > 3) return "subtree_too_large";
            if (PlayerEvidence(uid) || HasComp<MapComponent>(uid) || HasComp<MapGridComponent>(uid)) return "player_or_grid_in_subtree";
            if (HasComp<CleanupImmuneComponent>(uid)) return "cleanup_immune";
            if (HasComp<AdminCleanupProtectedComponent>(uid)) return "explicit_map_protection";
            if (MetaData(uid).EntityPaused || TerminatingOrDeleted(uid)) return "paused_or_retiring_descendant";
            if (mode is Mode.Floor or Mode.Space or Mode.Aged)
            {
                if (HasComp<MobStateComponent>(uid)) return "mob_in_subtree";
                if (FullStorage(uid)) return "nonempty_bag_or_crate";
            }
            else if (TryComp<MobStateComponent>(uid, out var mob))
            {
                if (mode == Mode.DeadNpcs && mob.CurrentState != MobState.Dead) return "living_descendant";
                if (mode == Mode.PeacefulNpcs && HostileOrUnknown(uid) is { } protection) return "descendant_" + protection;
                if (mode == Mode.Cleanbots && !IsCleanbot(uid)) return "other_mob_in_cleanbot";
            }
            var children = Transform(uid).ChildEnumerator;
            while (children.MoveNext(out var child)) { if (pending.Count + seen.Count > 8192) return "subtree_too_large"; pending.Push(child); }
        }
        return null;
    }

    private bool IsCleanbot(EntityUid uid) => MetaData(uid).EntityPrototype is { } prototype &&
        _prototypes.EnumerateAllParents<EntityPrototype>(prototype.ID, includeSelf: true).Any(p => p.id == "MobCleanBot");

    private string? AgedRejection(EntityUid uid)
    {
        var x = Transform(uid);
        if (x.Anchored || x.ChildCount != 0 || _containers.IsEntityOrParentInContainer(uid)) return "not_loose_age_trash";
        if (x.MapUid is not { } map) return "nullspace";
        if (x.ParentUid != map && !HasComp<MapGridComponent>(x.ParentUid)) return "attached_age_trash";
        var position = _transform.GetWorldPosition(x);
        if (_observers.Any(o => o.Map == map && Vector2.DistanceSquared(o.Position, position) <= 64 * 64)) return "near_observer";
        if (TryComp<CartridgeAmmoComponent>(uid, out var cartridge) && cartridge.Spent) return null;
        if (!TryComp<AgeCleanupComponent>(uid, out var age) || age.Due > _clock.CurTime || age.Kind is not (AgeCleanupKind.SpaceDebris or AgeCleanupKind.OpenedMail or AgeCleanupKind.LooseOrgan)) return "age_not_due";
        return null;
    }

    private string? SleepRejection(EntityUid uid, bool requireAwake)
    {
        var ancestor = uid; var seen = new HashSet<EntityUid>();
        while (Exists(ancestor) && seen.Add(ancestor))
        {
            if (HasComp<AdminCleanupProtectedComponent>(ancestor) || _manualKeep.Contains(ancestor)) return "administrator_or_map_exclusion";
            if (!TryComp<TransformComponent>(ancestor, out var parent) || parent.ParentUid == EntityUid.Invalid) break;
            ancestor = parent.ParentUid;
        }
        if (!TryComp<PhysicsComponent>(uid, out var body) || body.Awake != requireAwake || body.IgnorePaused || !body.SleepingAllowed ||
            body.BodyType != BodyType.Dynamic || body.LinearVelocity != Vector2.Zero || body.AngularVelocity != 0 || body.Force != Vector2.Zero || body.Torque != 0 ||
            !MetaData(uid).EntityPaused || PlayerEvidence(uid) || HasComp<MindContainerComponent>(uid) || HasComp<MobStateComponent>(uid) ||
            HasComp<InputMoverComponent>(uid) || HasComp<ProjectileComponent>(uid) || HasComp<JointComponent>(uid) || HasComp<JointRelayTargetComponent>(uid) || HasComp<CleanupImmuneComponent>(uid)) return "not_an_unchanged_paused_body";
        var x = Transform(uid);
        if (x.MapUid is not { } map || _observedMaps.Contains(map) || x.ChildCount != 0 || _containers.IsEntityOrParentInContainer(uid) ||
            x.ParentUid != map && !HasComp<MapGridComponent>(x.ParentUid) || HasComp<MapGridComponent>(uid) || HasComp<MapComponent>(uid)) return "protected_paused_body";
        return requireAwake && !body.CanCollide ? "noncolliding_body" : null;
    }

    private void Snapshot(Operation job)
    {
        RefreshPlayerProtection();
        if (job.Mode is Mode.Grids or Mode.ParkShips) { SnapshotGrids(job); return; }
        var seen = new HashSet<EntityUid>();
        void Add(EntityUid uid) { if (seen.Add(uid)) job.Scan.Add(uid); }
        switch (job.Mode)
        {
            case Mode.DeadNpcs or Mode.PeacefulNpcs or Mode.Cleanbots:
                var mobs = AllEntityQuery<MobStateComponent>();
                while (mobs.MoveNext(out var uid, out _)) if (job.Mode != Mode.Cleanbots || IsCleanbot(uid)) Add(uid);
                break;
            case Mode.SleepPaused:
                foreach (var (uid, _, _) in _physics.AwakeBodies) Add(uid);
                break;
            case Mode.Aged:
                var aged = AllEntityQuery<AgeCleanupComponent>();
                while (aged.MoveNext(out var uid, out _)) Add(uid);
                var casings = AllEntityQuery<CartridgeAmmoComponent>();
                while (casings.MoveNext(out var uid, out var cartridge)) if (cartridge.Spent) Add(uid);
                break;
            default:
                AddLooseSnapshot<PhysicsComponent>(job, seen);
                AddLooseSnapshot<ItemComponent>(job, seen);
                AddLooseSnapshot<DamageableComponent>(job, seen);
                break;
        }
    }

    private void AddLooseSnapshot<T>(Operation job, HashSet<EntityUid> seen) where T : IComponent
    {
        var query = AllEntityQuery<T, TransformComponent, MetaDataComponent>();
        while (query.MoveNext(out var uid, out _, out var x, out var meta))
        {
            if (meta.EntityPaused || x.Anchored || x.MapUid is not { } map || x.ParentUid != map && !(x.GridUid is { } grid && x.ParentUid == grid) || HasComp<MapComponent>(uid) || HasComp<MapGridComponent>(uid)) continue;
            if (seen.Add(uid)) job.Scan.Add(uid);
        }
    }

    private Target MakeTarget(EntityUid uid) => new() { Uid = uid, Meta = MetaData(uid), Label = $"{GetNetEntity(uid)} {Name(uid)}", Prototype = MetaData(uid).EntityPrototype?.ID ?? "(no prototype)" };

    private void Inspect(Operation job, EntityUid uid)
    {
        if (job.Mode is Mode.Grids or Mode.ParkShips) { InspectGrid(job, uid); return; }
        var rejection = EntityRejection(job.Mode, uid);
        if (rejection != null) { Count(job.Excluded, rejection); return; }
        var target = MakeTarget(uid);
        if (job.Mode == Mode.SleepPaused) { target.Body = Comp<PhysicsComponent>(uid); target.SleepTime = target.Body.SleepTime; }
        job.Targets.Add(target);
    }

    private bool ApplyEntity(Operation job, Target target)
    {
        if (TerminatingOrDeleted(target.Uid) || !ReferenceEquals(MetaData(target.Uid), target.Meta)) { Skip(job, target, "missing_or_identity_changed"); return false; }
        if (job.Mode == Mode.SleepPaused)
        {
            var undo = job.Phase == Phase.Undoing;
            var reject = SleepRejection(target.Uid, !undo);
            if (reject != null || !TryComp<PhysicsComponent>(target.Uid, out var body) || !ReferenceEquals(body, target.Body)) { Skip(job, target, reject ?? "physics_changed"); return false; }
            if (undo)
            {
                if (!_physics.WakeBody(target.Uid, body: body)) { Skip(job, target, "wake_failed"); return false; }
                _physics.SetSleepTime(body, target.SleepTime); job.Restored++; job.Sleeping.Remove(target.Uid); target.State = "RESTORED";
            }
            else
            {
                target.SleepTime = body.SleepTime;
                _physics.SetAwake((target.Uid, body), false);
                if (body.Awake) { Skip(job, target, "sleep_failed"); return false; }
                job.Sleeping[target.Uid] = target; job.Slept++; target.State = "SLEPT";
            }
            return true;
        }
        var rejection = EntityRejection(job.Mode, target.Uid);
        if (rejection != null) { Skip(job, target, rejection); return false; }
        if (job.Mode == Mode.Aged && !(TryComp<CartridgeAmmoComponent>(target.Uid, out var cartridge) && cartridge.Spent))
        {
            if (_age.DeleteEligible([GetNetEntity(target.Uid)], 1) != 1) { Skip(job, target, "native_age_rules_changed"); return false; }
            target.QueuedForDeletion = true; target.State = "DELETE QUEUED"; return true;
        }
        else Del(target.Uid);
        target.State = "REMOVED"; job.Deleted++; return true;
    }
}
