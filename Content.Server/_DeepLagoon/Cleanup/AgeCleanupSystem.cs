using System.Linq;
using Content.Server._DV.Mail.Components;
using Content.Server._DeepLagoon.Apartments;
using Content.Server._DeepLagoon.Performance;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._Mono.Cleanup;
using Content.Server.Atmos.Components;
using Content.Server.NPC.HTN;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Ghost;
using Content.Shared.Item;
using Content.Shared.Mind.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Projectiles;
using Content.Shared.Stacks;
using Content.Shared.Weapons.Misc;
using Robust.Shared.Physics;
using Robust.Shared.Configuration;
using Robust.Shared.Containers;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Player;
using Robust.Server.GameObjects;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._DeepLagoon.Cleanup;

public sealed partial class AgeCleanupSystem : EntitySystem
{
    [Dependency] private IGameTiming _clock = default!;
    [Dependency] private IConfigurationManager _configuration = default!;
    [Dependency] private SharedContainerSystem _containers = default!;
    [Dependency] private IPrototypeManager _prototypes = default!;
    private readonly HashSet<EntityUid> _tracked = new();
    private readonly Queue<EntityUid> _checks = new();
    private readonly HashSet<EntityUid> _scheduled = new();
    private TimeSpan _nextPass;
    private int _remaining;
    private readonly Stack<EntityUid> _playerCheckStack = new();
    private static readonly TimeSpan DebrisLifetime = TimeSpan.FromMinutes(15);
    public int TrackedCount => _tracked.Count;

    public readonly record struct Candidate(NetEntity Entity, string Name, AgeCleanupKind Kind,
        TimeSpan Since, TimeSpan Due, int Units);

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<AgeCleanupComponent, ComponentStartup>((uid, age, _) =>
        {
            _tracked.Add(uid);
            if (age.Kind == AgeCleanupKind.StrandedDrone) _stranded.Add(uid);
            Schedule(uid);
        });
        SubscribeLocalEvent<PhysicsComponent, EntParentChangedMessage>(OnPhysicsParent);
        EntityManager.ComponentAdded += OnPhysicsAdded;
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _checks.Clear();
            _scheduled.Clear();
            _tracked.Clear();
            _remaining = 0;
            DroneCargoSeparated = DroneCargoBlocked = DroneActivityExtensions = 0;
            _stranded.Clear();
            DroneThrustLosses = DroneThrustRecoveries = DroneCombatHits = DroneCombatExtensions = 0;
            _nextPass = TimeSpan.Zero;
        });
        SubscribeLocalEvent<AgeCleanupComponent, ComponentRemove>((uid, _, _) =>
        {
            _tracked.Remove(uid);
            _stranded.Remove(uid);
        });
        SubscribeLocalEvent<AgeCleanupComponent, EntParentChangedMessage>(OnParentChanged);
        SubscribeLocalEvent<NpcDroneCleanupComponent, ComponentStartup>((uid, drone, args) =>
        {
            OnDroneStartup(uid, drone, args);
            Schedule(uid);
        });
        SubscribeLocalEvent<NpcDroneCoreCleanupComponent, EntityTerminatingEvent>(OnCoreTerminating);
        SubscribeLocalEvent<NpcDroneCoreCleanupComponent, ComponentStartup>(OnCoreStartup);
        SubscribeLocalEvent<NpcDroneCoreCleanupComponent, EntParentChangedMessage>(OnCoreParentChanged);
        SubscribeLocalEvent<NpcDroneStockComponent, StackCountChangedEvent>((_, stock, args) =>
        {
            // A deposit into an existing stack need not create a new entity.
            if (args.NewCount > args.OldCount)
                stock.Identity = Guid.Empty;
        });
        InitializeDroneSalvage();
        InitializeDronePropulsion();
        InitializeOrgans();
    }

    public override void Shutdown()
    {
        EntityManager.ComponentAdded -= OnPhysicsAdded;
        base.Shutdown();
    }

    private void OnPhysicsAdded(AddedComponentEventArgs args)
    {
        // Most bodies are attached before the initial parent notification.
        // Also cover a body added to an already initialized entity in space.
        if (args.BaseArgs.Component is not PhysicsComponent) return;
        var uid = args.BaseArgs.Owner;
        if (TryComp<TransformComponent>(uid, out var transform) && transform.Initialized &&
            transform.ParentUid == transform.MapUid && IsSpaceDebris(uid))
            Schedule(uid);
    }

    public override void Update(float frameTime)
    {
        CheckThrustRecovery();
        if (_remaining == 0)
        {
            if (_clock.CurTime < _nextPass) return;
            _nextPass = _clock.CurTime + TimeSpan.FromSeconds(10);
            _remaining = _checks.Count;
        }
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < 128 && _remaining > 0 && _checks.TryDequeue(out var uid); i++)
        {
            _remaining--;
            _scheduled.Remove(uid);
            CheckCandidate(uid);
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 1) break;
        }
    }

    // Keep only timed objects and possible debris. A physics body on a floor
    // (walls, cables, machinery) needs no second world-wide linked list.
    private void OnPhysicsParent(Entity<PhysicsComponent> body, ref EntParentChangedMessage args)
    {
        if (args.Transform.MapUid is { } map && args.Transform.ParentUid == map &&
            !args.Transform.Anchored && args.Transform.GridUid == null && !HasComp<MapGridComponent>(map)
            && IsSpaceDebris(body.Owner))
            Schedule(body.Owner);
    }

    private void Schedule(EntityUid uid)
    {
        if (_scheduled.Add(uid)) _checks.Enqueue(uid);
    }

    private void CheckCandidate(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid)) return;
        var staged = EntityManager.System<StagedMapDeletionSystem>();
        if (!staged.IsPending(uid) && !MetaData(uid).EntityPaused)
        {
            if (TryComp<NpcDroneCleanupComponent>(uid, out var drone) && SalvageEnabled &&
                (drone.Defeated ? IsUnclaimedDefeatedDrone(uid) : RefreshDronePropulsion(uid, drone)) &&
                TryComp<AgeCleanupComponent>(uid, out var timer) && IsDroneTimer(timer.Kind))
            {
                // The retirement queue inspects the cargo incrementally. Never scan
                // the entire graph here just to repeat that work on admission.
                if (DroneCargoRetryDue(uid, timer) && CanContinueDroneCleanup(uid, false))
                    staged.QueueGridCleanup(uid);
            }
            else if (IsDue(uid) && CleanupEnt(uid) && !HasComp<NpcDroneCleanupComponent>(uid))
                return;
        }
        if (_tracked.Contains(uid) || HasComp<NpcDroneCleanupComponent>(uid) || IsSpaceDebris(uid) ||
            (MetaData(uid).EntityPaused && IsLooseOrgan(uid)))
            Schedule(uid);
    }

    private bool CleanupEnt(EntityUid uid) => HasComp<MapGridComponent>(uid)
        ? EntityManager.System<StagedMapDeletionSystem>().QueueGridCleanup(uid)
        : EntityManager.TryQueueDeleteEntity(uid);

    public void MarkOpenedMail(EntityUid uid)
    {
        var seconds = _configuration.GetCVar(AgeCleanupCVars.OpenedMailSeconds);
        if (!float.IsFinite(seconds) || seconds <= 0)
            return;
        Mark(uid, AgeCleanupKind.OpenedMail, TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 86400)));
    }

    private void Mark(EntityUid uid, AgeCleanupKind kind, TimeSpan delay)
    {
        var component = EnsureComp<AgeCleanupComponent>(uid);
        if (kind == AgeCleanupKind.StrandedDrone) _stranded.Add(uid);
        else _stranded.Remove(uid);
        component.Kind = kind;
        component.Since = _clock.CurTime;
        component.Due = _clock.CurTime + delay;
        _tracked.Add(uid);
        Schedule(uid);
    }

    /// <summary>
    /// Root-level loose objects on a space map, including detached machinery. Classification does
    /// not include temporary recovery protection, so legacy cleanup cannot bypass that protection.
    /// </summary>
    public bool IsSpaceDebris(EntityUid uid)
    {
        // Loose items have their own movement-based lifetime, including in space.
        if (HasComp<ItemComponent>(uid))
            return false;
        if (!TryComp<TransformComponent>(uid, out var transform) || transform.MapUid is not { } map
            || transform.ParentUid != map || transform.GridUid != null || transform.Anchored
            || HasComp<MapComponent>(uid) || HasComp<MapGridComponent>(uid) || HasComp<MapGridComponent>(map)
            || HasComp<CleanupImmuneComponent>(uid) || HasComp<MindContainerComponent>(uid)
            || HasComp<ActorComponent>(uid) || HasComp<MobStateComponent>(uid) || HasComp<GhostComponent>(uid)
            || HasComp<ProjectileComponent>(uid))
            return false;
        return !TryComp<MapAtmosphereComponent>(map, out var atmosphere) || atmosphere.Space;
    }

    public bool IsDue(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid) ||
            EntityManager.IsQueuedForDeletion(uid) || EntityManager.System<CargoProtectionSystem>().IsBranchProtected(uid) ||
            EntityManager.System<DroneEjectedCargoSystem>().IsInTrackedBatch(uid))
            return false;

        if (TryComp<NpcDroneCleanupComponent>(uid, out var npc) && !npc.Defeated && !MetaData(uid).EntityPaused)
            RefreshDronePropulsion(uid, npc);

        if (HasComp<Content.Shared.Body.Organ.OrganComponent>(uid) &&
            (!TryComp<AgeCleanupComponent>(uid, out var organAge) ||
             organAge.Kind != AgeCleanupKind.LooseOrgan))
        {
            if (organAge != null)
                RemComp<AgeCleanupComponent>(uid);

            if (IsLooseOrgan(uid))
                Mark(uid, AgeCleanupKind.LooseOrgan,
                    TimeSpan.FromMinutes(10));

            return false;
        }

        if (!TryComp<AgeCleanupComponent>(uid, out var age))
        {
            if (IsSpaceDebris(uid) && !HasPlayerTow(uid))
            {
                Mark(uid, AgeCleanupKind.SpaceDebris,
                    DebrisLifetime);
            }
            else if (TryComp<NpcDroneCleanupComponent>(
                         uid, out var drone) &&
                     drone.Defeated &&
                     IsUnclaimedDefeatedDrone(uid))
            {
                Mark(uid, AgeCleanupKind.DefeatedDrone,
                    DroneLifetime);
            }

            return false;
        }

        var eligible = age.Kind switch
        {
            AgeCleanupKind.SpaceDebris =>
                IsSpaceDebris(uid) && !HasPlayerTow(uid),

            AgeCleanupKind.OpenedMail =>
                TryComp<MailComponent>(uid, out var mail) &&
                !mail.IsEnabled &&
                (!_containers.TryGetContainer(
                    uid, "contents", out var contents) ||
                 contents.ContainedEntities.Count == 0),

            AgeCleanupKind.DefeatedDrone =>
                IsUnclaimedDefeatedDrone(uid),

            AgeCleanupKind.StrandedDrone =>
                IsUnclaimedStrandedDrone(uid),

            AgeCleanupKind.LooseOrgan =>
                IsLooseOrgan(uid),

            _ => false,
        };

        if (!eligible)
        {
            if (age.Kind != AgeCleanupKind.OpenedMail)
                RemComp<AgeCleanupComponent>(uid);

            return false;
        }

        return !MetaData(uid).EntityPaused &&
               _clock.CurTime >= age.Due &&
               !ContainsProtectedContents(uid, age.Kind) &&
               (age.Kind != AgeCleanupKind.LooseOrgan ||
                !IsOrganObserved(uid));
    }
    private void OnParentChanged(EntityUid uid, AgeCleanupComponent age, ref EntParentChangedMessage args)
    {
        if (age.Kind == AgeCleanupKind.LooseOrgan && !IsLooseOrgan(uid))
            RemComp<AgeCleanupComponent>(uid);
        if (age.Kind == AgeCleanupKind.SpaceDebris && !IsSpaceDebris(uid))
            RemComp<AgeCleanupComponent>(uid);
    }

    public IReadOnlyList<Candidate> GetCandidates(int limit = 200)
    {
        var result = new List<Candidate>(Math.Clamp(limit, 0, 1000));
        foreach (var uid in _tracked)
        {
            if (result.Count >= limit)
                break;
            if (TerminatingOrDeleted(uid) || !TryComp<AgeCleanupComponent>(uid, out var age))
                continue;
            result.Add(new(GetNetEntity(uid), Name(uid), age.Kind, age.Since, age.Due,
                TryComp<StackComponent>(uid, out var stack) ? stack.Count : 1));
        }
        return result;
    }

    /// <summary>Only admit requests that require no cargo transfer. Ejection is an automatic retirement step.</summary>
    public int DeleteEligible(IEnumerable<NetEntity> requested, int limit = 32)
    {
        var deleted = 0;
        foreach (var net in requested.Take(Math.Clamp(limit, 0, 32)))
            if (TryGetEntity(net, out var uid) && uid is { } entity && IsDue(entity) && CleanupEnt(entity))
                deleted++;
        return deleted;
    }

    // Ordinary wrecks may be cheap enough to scrap even with a full bag, or
    // have IgnorePrice. Keep cargo safe independently of its appraisal.
    internal bool HasProtectedGridContents(EntityUid root, EntityUid? branch = null) =>
        ContainsProtectedContents(root, null, branch);

    private bool ContainsProtectedContents(EntityUid root, AgeCleanupKind? kind, EntityUid? branch = null)
    {
        var protectCargo = kind is null or AgeCleanupKind.SpaceDebris or AgeCleanupKind.DefeatedDrone or AgeCleanupKind.StrandedDrone;
        var drone = CompOrNull<NpcDroneCleanupComponent>(root);
        if (protectCargo && drone != null && SalvageEnabled && (drone.Defeated || _stranded.Contains(root)))
            return !InspectDroneCargo(root, drone, branch);
        var stock = drone?.StockIdentity ?? Guid.Empty;
        var cleanup = EntityManager.System<AdminCleanupSystem>();
        var storage = EntityManager.System<PersonalStorageSystem>();
        _playerCheckStack.Clear();
        _playerCheckStack.Push(branch ?? root);

        try
        {
            while (_playerCheckStack.TryPop(out var uid))
            {
                if (protectCargo)
                {
                    if (EntityManager.System<CargoProtectionSystem>().IsProtected(uid) ||
                        cleanup.FullStorage(uid) || HasComp<AdminCleanupProtectedComponent>(uid) ||
                        storage.IsReserved(uid) || HasComp<ApartmentElevatorReservedComponent>(uid))
                        return true;
                    if (uid != root && HasComp<ItemComponent>(uid))
                    {
                        if (HasComp<LooseItemCleanupComponent>(uid) || HasComp<CleanupImmuneComponent>(uid))
                            return true;
                        if ((kind != null || drone != null) &&
                            (stock == Guid.Empty || !TryComp<NpcDroneStockComponent>(uid, out var item) || item.Identity != stock))
                            return true;
                    }
                }

                if (HasComp<ActorComponent>(uid) ||
                    TryComp<MindContainerComponent>(
                        uid, out var mind) && mind.HasMind)
                {
                    return true;
                }

                var children = Transform(uid).ChildEnumerator;

                while (children.MoveNext(out var child))
                    _playerCheckStack.Push(child);
            }

            return false;
        }
        finally
        {
            _playerCheckStack.Clear();
        }
    }

    private bool IsDroneCore(EntityUid uid) => Prototype(uid) is { } prototype &&
        _prototypes.EnumerateAllParents<EntityPrototype>(prototype.ID, includeSelf: true)
            .Any(parent => parent.id == "NpcStationAiRammer");

    private void OnDroneStartup(EntityUid uid, NpcDroneCleanupComponent drone, ComponentStartup args)
    {
        drone.Cores.Clear();
        drone.LinearEngines.Clear();
        var children = Transform(uid).ChildEnumerator;
        while (children.MoveNext(out var child))
        {
            RegisterLinearEngine(drone, child);
            if ((HasComp<NpcDroneCoreCleanupComponent>(child) || HasComp<HTNComponent>(child)) && IsDroneCore(child))
                drone.Cores.Add(child);
        }
        drone.CoresInitialized = true;
        if (drone.Cores.Count > 0)
            drone.Defeated = false;
    }

    private void OnCoreStartup(EntityUid uid, NpcDroneCoreCleanupComponent core, ComponentStartup args)
    {
        if (!IsDroneCore(uid) || Transform(uid).GridUid is not { } grid || !TryComp<NpcDroneCleanupComponent>(grid, out var drone))
            return;
        drone.Cores.Add(uid);
        drone.Defeated = false;
        if (TryComp<AgeCleanupComponent>(grid, out var age) && age.Kind == AgeCleanupKind.DefeatedDrone)
            RemComp<AgeCleanupComponent>(grid);
    }

    private void OnCoreTerminating(EntityUid uid, NpcDroneCoreCleanupComponent core, ref EntityTerminatingEvent args)
    {
        if (!IsDroneCore(uid) || Transform(uid).GridUid is not { } grid || TerminatingOrDeleted(grid)
            || !TryComp<NpcDroneCleanupComponent>(grid, out var drone))
            return;
        LostDroneCore(grid, uid, drone);
    }

    private void OnCoreParentChanged(EntityUid uid, NpcDroneCoreCleanupComponent core, ref EntParentChangedMessage args)
    {
        if (!IsDroneCore(uid))
            return;
        if (args.OldParent is { } old && !TerminatingOrDeleted(old) && TryComp<NpcDroneCleanupComponent>(old, out var previous))
            LostDroneCore(old, uid, previous);
        if (Transform(uid).GridUid is { } grid && TryComp<NpcDroneCleanupComponent>(grid, out var drone))
        {
            drone.Cores.Add(uid);
            drone.Defeated = false;
            if (TryComp<AgeCleanupComponent>(grid, out var age) && age.Kind == AgeCleanupKind.DefeatedDrone)
                RemComp<AgeCleanupComponent>(grid);
        }
    }

    private bool IsPlayerTowAnchor(EntityUid uid, EntityUid wreck)
    {
        if (TerminatingOrDeleted(uid))
            return false;
        if (HasComp<ActorComponent>(uid) || TryComp<MindContainerComponent>(uid, out var mind) && mind.HasMind)
            return true;
        if (uid != wreck && HasShipClaim(uid))
            return true;
        var grid = Transform(uid).GridUid;
        return grid is { } ship && ship != wreck && HasShipClaim(ship);
    }

    private bool HasPlayerTow(EntityUid uid)
    {
        if (TryComp<TetheredComponent>(uid, out var tether) && IsPlayerTowAnchor(tether.Tetherer, uid))
            return true;
        if (TryComp<JointComponent>(uid, out var joints) && joints.GetJoints.Values.Any(joint =>
            IsPlayerTowAnchor(joint.BodyAUid, uid) || IsPlayerTowAnchor(joint.BodyBUid, uid)))
            return true;
        if (!TryComp<JointRelayTargetComponent>(uid, out var relay))
            return false;
        foreach (var hook in relay.Relayed)
            if (TryComp<JointComponent>(hook, out var hookJoints) && hookJoints.GetJoints.Values.Any(joint =>
                    IsPlayerTowAnchor(joint.BodyAUid, uid) || IsPlayerTowAnchor(joint.BodyBUid, uid)))
                return true;
        return false;
    }
}
