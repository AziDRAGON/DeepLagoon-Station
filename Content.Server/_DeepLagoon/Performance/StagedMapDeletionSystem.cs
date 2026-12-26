using System.Diagnostics;
using System.Linq;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server._Mono.Cleanup;
using Content.Server.Salvage.Expeditions;
using Content.Shared.Mind.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Content.Shared.Stacks;
using Robust.Shared.Audio.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Spawners;
using Robust.Shared.Timing;

namespace Content.Server._DeepLagoon.Performance;

/// <summary>
/// Retires unloaded maps/grids a branch at a time, using normal entity deletion for each branch.
/// Containers and mobs remain atomic subtrees; no entity/component teardown runs on a worker.
/// </summary>
public sealed partial class StagedMapDeletionSystem : EntitySystem
{
    [Dependency] private SharedMapSystem _maps = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private IGameTiming _timing = default!;
    private sealed class Removal(EntityUid root)
    {
        public readonly EntityUid Root = root;
        public readonly Stack<EntityUid> Parents = new([root]);
        public long Branches;
        public int Quantum;
        public double MaximumMs;
        public readonly long Started = System.Diagnostics.Stopwatch.GetTimestamp();
        public bool UnclaimedExpedition;
        public bool AutomaticGrid;
        public bool SpaceStagingMap;
        public bool NewCargo;
        public bool DefeatedDrone;
        // A manager request can waive age only for the exact timer it inspected.
        // A cancelled or replaced timer must never transfer this waiver to another job.
        public Component? ManagerTimer;
        public DebrisCleanupKind? WorldDebris;
        public GridCargoScan? ApprovedCargo;
        public CargoTransaction? Cargo;
        public string? CleanupCategory;
        public TimeSpan CleanupRequested;
        public bool DestinationWasEnabled;
        public bool Priority;
        public TimeSpan RetryAt;
        public RetirementClass Kind;
        public TimeSpan Entered;
        public long Order;
        public LinkedListNode<Removal> AgeNode = default!;
        public LinkedListNode<Removal>? ReservedNode;
        public bool Aged;
        public bool WaitRecorded;
        public bool SmallGrid;
    }
    private const int BranchQuantum = 64;
    internal const int MaxEmptyStagesPerUpdate = 4;
    private readonly Dictionary<EntityUid, LinkedListNode<Removal>> _roots = new();
    private readonly Queue<LinkedListNode<Removal>> _promotions = new();
    // Ordinary retries all have the same delay, so insertion order is deadline
    // order. Promotions can arrive out of order and must keep the original deadline.
    private readonly LinkedList<Removal> _waiting = new();
    private readonly PriorityQueue<LinkedListNode<Removal>, TimeSpan> _priorityRetries = new();
    private int _mixedSteps;
    private readonly HashSet<EntityUid> _checkedThisUpdate = new();
    private readonly HashSet<EntityUid> _deferredRoots = new();
    public int PendingCount => _roots.Count;
    public int DeferredCount => _deferredRoots.Count;
    public long CompletedCount { get; private set; }
    public long DeletedBranches { get; private set; }
    public bool IsPending(EntityUid root) => _roots.ContainsKey(root);

    // Admission may cover thousands of roots. One read-only preview can share a
    // conservative snapshot. Destructive operations always read live references.
    internal void CopyManagerProtection(HashSet<EntityUid> destination)
    {
        RefreshRetirementProtection(EntityUid.Invalid);
        destination.Clear();
        destination.UnionWith(_retirementProtection);
    }
    internal EntityUid? DeletingDroneBranch { get; private set; }
    public long ProtectionScans { get; private set; }
    public long IndexedChecks { get; private set; }

    public override void Initialize()
    {
        base.Initialize();
        InitializeQueues();
        EntityManager.ComponentAdded += OnProtectionAdded;
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            ClearRetirementIndex();
            CargoReturned = CargoNotReturned = CargoNodesInspected = 0;
        });
        SubscribeLocalEvent<EntParentChangedMessage>(OnProtectionMoved);
        SubscribeLocalEvent<StackComponent, StackCountChangedEvent>(OnStackChanged);
        // Audio starts in nullspace. EntityPausedEvent fires before the transform
        // gets its new map UID, so inspect the destination after reparenting.
        SubscribeLocalEvent<AudioComponent, EntParentChangedMessage>(OnAudioParentChanged);
    }

    private void OnStackChanged(EntityUid uid, StackComponent stack, StackCountChangedEvent args)
    {
        if (_roots.Count != 0 && args.NewCount > args.OldCount &&
            TryComp<TransformComponent>(uid, out var transform) && transform.GridUid is { } grid &&
            _roots.TryGetValue(grid, out var pending) && pending.Value.AutomaticGrid)
            pending.Value.NewCargo = true;
    }

    private void OnAudioParentChanged(EntityUid uid, AudioComponent sound, ref EntParentChangedMessage args)
    {
        if (_roots.Count == 0 || !HasComp<TimedDespawnComponent>(uid) ||
            MetaData(uid) is not { EntityPaused: true, EntityPrototype.ID: "Audio" })
            return;
        var transform = Transform(uid);
        if (transform.ChildCount == 0 && transform.MapUid is { } map && IsPending(map) &&
            TryComp<MapComponent>(map, out var component) && !component.MapInitialized &&
            !sound.Params.Loop && !sound.Global && sound.PauseTime == null &&
            sound.State == AudioState.Playing)
            QueueDel(uid);
    }

    /// <summary>A live ship is waiting for this saved root to finish retiring.</summary>
    public void Prioritize(EntityUid root)
    {
        if (!_roots.TryGetValue(root, out var node) || node.Value.Priority) return;
        node.Value.Priority = true;
        // A deletion callback may request this very root. Only change queues
        // between steps, when the caller has finished updating its traversal.
        _promotions.Enqueue(node);
    }

    private Removal? NextRemoval()
    {
        // Bound scheduler work too. A burst of requests or retries must never
        // require rebuilding the backlog before deleting the first branch.
        if (_promotions.TryDequeue(out var requested))
            Promote(requested);

        var now = _timing.CurTime;
        if (_priorityRetries.TryPeek(out _, out var due) && due <= now)
        {
            var dueNode = _priorityRetries.Dequeue();
            Promote(dueNode);
            MakeReady(dueNode);
        }
        if (_waiting.First is { } retry && retry.Value.RetryAt <= now)
        {
            _waiting.RemoveFirst();
            if (retry.Value.Priority) Promote(retry);
            MakeReady(retry);
        }

        if (PriorityQueue.First == null || !HasReadyBackground())
        {
            _mixedSteps = 0;
            return PriorityQueue.First?.Value ?? NextBackground();
        }

        // Three priority quanta for one ordinary quantum under sustained
        // contention. Count even failed steps, including a protected arrival.
        var urgent = _mixedSteps < 3 * BranchQuantum;
        _mixedSteps = (_mixedSteps + 1) % (4 * BranchQuantum);
        return urgent ? PriorityQueue.First.Value : NextBackground();
    }

    /// <summary>
    /// Deletes one cancelled load branch, including a root linked by the loader
    /// before its transform has been initialized.
    /// </summary>
    public void DeleteBranch(EntityUid entity)
    {
        if (!Exists(entity))
            return;

        // Incremental loading can yield after MergeMaps has linked an allocated
        // grid to its staging map, before Startup initializes its transform.
        // Ordinary deletion expects such a transform not to be in its parent's
        // child set. Use the supported pre-initialization transform setter to
        // remove that link first, without starting components or spawning stock.
        if (TryComp<TransformComponent>(entity, out var transform) &&
            !transform.Initialized &&
            TryComp<TransformComponent>(transform.ParentUid, out var parent))
        {
            _transform.SetCoordinates(entity, transform,
                new EntityCoordinates(EntityUid.Invalid, transform.LocalPosition), oldParent: parent);
        }

        Del(entity);
    }

    /// <summary>
    /// Whether spawning at valid coordinates would put an entity on a retiring map or grid.
    /// Map-relative coordinates also need a spatial check: spawning can attach to a grid at that point.
    /// </summary>
    public bool IsPendingAt(EntityCoordinates coordinates)
    {
        // The isolated graph is already private while its lifecycle links
        // are being detached, before the first root is added to this queue.
        if (EntityManager.System<SpaceChunks.SpaceChunkSystem>().IsStagingMap(_transform.GetMap(coordinates)))
            return true;
        if (_roots.Count == 0)
            return false;

        if (HasPendingAncestor(coordinates.EntityId)
            || (_transform.GetMap(coordinates) is { } map && IsPending(map))
            || (_transform.GetGrid(coordinates) is { } grid && IsPending(grid)))
            return true;

        return _maps.TryFindGridAt(_transform.ToMapCoordinates(coordinates), out var spatialGrid, out _)
            && IsPending(spatialGrid);
    }

    public bool QueueGridCleanup(EntityUid root)
    {
        if (IsPending(root) || !HasComp<MapGridComponent>(root) || HasComp<MapComponent>(root)) return false;
        Queue(root, true);
        return IsPending(root);
    }

    internal bool QueueManagerCleanup(EntityUid root, Component timer, GridCargoScan? scan)
    {
        if (scan is not { Result: CargoScanResult.Ready } || scan.Grid != root ||
            timer is AgeCleanupComponent drone &&
            (!AgeCleanupSystem.IsDroneTimer(drone.Kind) || !EntityManager.System<AgeCleanupSystem>().UsesDroneCleanup(root)) ||
            timer is WorldDebrisCleanupComponent && !EntityManager.System<WorldDebrisCleanupSystem>().Handles(root) ||
            timer is not (AgeCleanupComponent or WorldDebrisCleanupComponent) || !QueueGridCleanup(root))
            return false;
        _roots[root].Value.ManagerTimer = timer;
        _roots[root].Value.ApprovedCargo = scan;
        return true;
    }

    public void Queue(EntityUid root) => Queue(root, false);

    // Only successful SpaceChunks publication or retirement can opt in.
    // Cancelled loads and ordinary maps keep the single-finalization limit.
    internal void QueueSpaceStagingMap(EntityUid root) => Queue(root, false, spaceStagingMap: true);

    private bool IsEmptyStage(Removal removal) =>
        removal.SpaceStagingMap && removal.Branches == 0 &&
        TryComp<MapComponent>(removal.Root, out var map) && !map.MapInitialized &&
        !HasComp<MapGridComponent>(removal.Root) &&
        TryComp<TransformComponent>(removal.Root, out var transform) && transform.ChildCount == 0;

    private void Queue(EntityUid root, bool automaticGrid, bool spaceStagingMap = false)
    {
        if (!Exists(root) || EntityManager.IsQueuedForDeletion(root) || HasPendingAncestor(root)) return;
        var unclaimed = TryComp<SalvageExpeditionComponent>(root, out var expedition) && expedition.DispatchExpiresAt != null;
        var removal = new Removal(root)
        {
            UnclaimedExpedition = unclaimed,
            AutomaticGrid = automaticGrid,
            SpaceStagingMap = spaceStagingMap,
            DefeatedDrone = automaticGrid && EntityManager.System<AgeCleanupSystem>().UsesDroneCleanup(root),
        };
        if (automaticGrid && TryComp<WorldDebrisCleanupComponent>(root, out var debris) &&
            EntityManager.System<WorldDebrisCleanupSystem>().Enabled)
            removal.WorldDebris = EntityManager.System<WorldDebrisCleanupSystem>().Kind(root, debris);
        var node = new LinkedListNode<Removal>(removal);
        if (!_roots.TryAdd(root, node)) return;
        if (removal.DefeatedDrone || removal.WorldDebris != null)
        {
            removal.CleanupCategory = removal.WorldDebris?.ToString() ??
                (Comp<NpcDroneCleanupComponent>(root).Defeated ? "DefeatedDrone" : "StrandedDrone");
            removal.CleanupRequested = _timing.RealTime;
            CleanupCounters(removal.CleanupCategory).Admitted++;
        }
        // Paused maps remain addressable by FTL. Explicitly withdraw the destination
        // before any asynchronous teardown can start.
        if (TryComp<FTLDestinationComponent>(root, out var destination))
        {
            removal.DestinationWasEnabled = destination.Enabled;
            destination.Enabled = false;
            Dirty(root, destination);
        }
        if (TryComp<MapComponent>(root, out var map)) _maps.SetPaused(map.MapId, true);
        removal.SmallGrid = IsSmallGrid(root);
        EnterLane(removal, Classify(removal));
        MakeReady(node);
        if (expedition != null)
            Log.Info($"Queued expedition retirement: root={root} stage={expedition.Stage} unclaimed={removal.UnclaimedExpedition} pending={PendingCount}");
    }

    public override void Update(float frameTime)
    {
        ObserveQueues();
        if (_roots.Count == 0) return;
        if (!HasReadyBackground() && PriorityQueue.Count == 0 && _promotions.Count == 0 &&
            (_waiting.First == null || _waiting.First.Value.RetryAt > _timing.CurTime) &&
            (!_priorityRetries.TryPeek(out _, out var due) || due > _timing.CurTime)) return;
        _checkedThisUpdate.Clear();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var steps = 0;
        var emptyStages = 0;
        var smallFinalizations = 0;
        var adaptive = EntityManager.System<AdaptiveLoadSystem>();
        var catchUp = _policy.BoostMaps && RetirementPolicy.CanAccelerate(adaptive.Tps, adaptive.RecoveryTps, adaptive.TickWorkMs);
        using var slice = adaptive.BackgroundWork.AcquireRetirement(.004 * adaptive.BackgroundFactor, catchUp);
        if (!slice.Granted)
        {
            DeniedSlices++;
            return;
        }
        var budget = 4 * adaptive.BackgroundFactor;
        if (adaptive.Enabled && double.IsFinite(adaptive.TickWorkMs) && adaptive.TickWorkMs > 0)
        {
            // Share the remaining tick headroom instead of spending the full cleanup
            // allowance on top of a tick that is already at its limit. Keep a small
            // floor so retired maps cannot remain forever during a busy round.
            budget = Math.Min(budget, Math.Max(.25, 1000.0 / 30 - adaptive.TickWorkMs - 2));
        }
        var deadline = Math.Min(slice.Deadline, started + (long)(budget * System.Diagnostics.Stopwatch.Frequency / 1000));
        GrantedBudgetMs += Math.Min(slice.Seconds * 1000, budget);
        // A granted progress slice may expire during setup or a scheduler/GC
        // pause. Always perform one bounded step; otherwise even the adaptive
        // starvation allowance can repeatedly finish without retiring anything.
        while (steps < 128 &&
               (steps == 0 || System.Diagnostics.Stopwatch.GetTimestamp() < deadline) &&
               NextRemoval() is { } removal)
        {
            using var timer = new StepTimer(this, removal.Kind, System.Diagnostics.Stopwatch.GetTimestamp(), deadline);
            var metrics = _lanes[(int)removal.Kind];
            steps++;
            // A dispatch can be claimed after its expiry was queued, or a previously
            // accepted flight can still be inbound. The old deletion intent is stale.
            if (_checkedThisUpdate.Add(removal.Root) && CancelClaimedDispatchRetirement(removal))
                continue;
            if (removal.Cargo is { Cancelling: true })
            {
                if (!SettleCargo(removal, deadline, completed: false)) break;
                CancelAutomaticRemoval(removal);
                continue;
            }
            if (TerminatingOrDeleted(removal.Root))
            {
                if (!SettleCargo(removal, deadline, completed: true)) break;
                RemoveHead(removal, completed: true);
                CompletedCount++;
                if (removal.MaximumMs >= 10)
                    Log.Debug($"Staged map deletion complete: root={removal.Root} branches={removal.Branches} max_branch_ms={removal.MaximumMs:F2} wall_ms={System.Diagnostics.Stopwatch.GetElapsedTime(removal.Started).TotalMilliseconds:F1}");
                continue;
            }
            // A previous deletion callback may have populated the next map.
            // Never combine a normal branch with an empty-map batch.
            var emptyStage = IsEmptyStage(removal);
            if (emptyStages != 0 && !emptyStage || smallFinalizations != 0 && (!removal.SmallGrid || removal.Priority))
                break;
            if (removal.Kind == RetirementClass.EmptyStage)
                _stageSteps = Math.Min(MaxEmptyStagesPerUpdate * 3, _stageSteps + 1);
            else if (removal.Kind != RetirementClass.Arrival)
                _stageSteps = 0;

            bool cancel;
            bool protect;
            try
            {
                cancel = removal.AutomaticGrid && !StillAbandoned(removal);
                protect = !cancel && BranchProtected(removal.Root);
            }
            catch (Exception ex)
            {
                DeferOrCancelCargo(removal, "protection_failed: " + ex.Message);
                continue;
            }
            if (cancel)
            {
                CancelAutomaticRemoval(removal);
                continue;
            }
            if (protect)
            {
                DeferOrCancelCargo(removal, "player_ship_or_inbound_flight");
                continue;
            }
            if ((removal.WorldDebris != null || removal.DefeatedDrone) && removal.Branches == 0)
            {
                try
                {
                    if (!PrepareCargo(removal, deadline, out var pause) || removal.NewCargo)
                    {
                        CancelAutomaticRemoval(removal);
                        continue;
                    }
                    if (pause)
                    {
                        YieldCargoTurn(removal);
                        break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning($"Cargo preparation cancelled for {removal.Root}: {ex.Message}");
                    CancelAutomaticRemoval(removal);
                    continue;
                }
            }
            if (_deferredRoots.Remove(removal.Root))
                metrics.Deferred--;
            // An empty stack is not proof of completion if a callback left the
            // root alive. Only actual entity termination completes the request.
            if (removal.Parents.Count == 0) removal.Parents.Push(removal.Root);
            var parent = removal.Parents.Peek();
            if (!IsRetirementDescendant(parent, removal.Root)) { removal.Parents.Pop(); continue; }
            if (!TryComp<TransformComponent>(parent, out var transform)) { removal.Parents.Pop(); continue; }
            var children = transform.ChildEnumerator;
            EntityUid child;
            // Cancelled loads can also retire individual entities. Preserve
            // normal atomic mob/container teardown instead of peeling their
            // internal organs, actions or inventory off as independent roots.
            if (!HasComp<MapComponent>(parent) && !HasComp<MapGridComponent>(parent)) child = parent;
            else if (!children.MoveNext(out child)) child = parent;

            if (child != parent)
            {
                if (!TryComp<TransformComponent>(child, out var current) || current.ParentUid != parent)
                {
                    DeferOrCancelCargo(removal, "stale_child");
                    continue;
                }
                var grid = HasComp<MapGridComponent>(child);
                // Pre-init reparenting can bypass EntParentChangedMessage. Always
                // revalidate an uninitialized branch or an atomic subtree, which
                // could contain a silently attached protected descendant.
                if (_indexedRoot == removal.Root && (!current.Initialized || !grid && current.ChildCount > 0))
                {
                    _indexedRoot = EntityUid.Invalid;
                    try { protect = IsRetirementProtected(removal.Root); }
                    catch (Exception ex)
                    {
                        DeferOrCancelCargo(removal, "protection_failed: " + ex.Message);
                        continue;
                    }
                    if (protect)
                    {
                        DeferOrCancelCargo(removal, "protected_subtree");
                        continue;
                    }
                }
                if (grid) { removal.Parents.Push(child); continue; }
            }
            try
            {
                // A storage reservation can appear without a move or a new
                // component. Recheck only the branch about to be consumed.
                if (removal.AutomaticGrid && (removal.Branches > 0 || removal.WorldDebris != null || removal.DefeatedDrone) && child != removal.Root &&
                    (removal.WorldDebris != null
                        ? !EntityManager.System<WorldDebrisCleanupSystem>().SafeBranch(removal.Root, child)
                        : EntityManager.System<AgeCleanupSystem>().HasProtectedGridContents(removal.Root, child)))
                {
                    CancelAutomaticRemoval(removal);
                    continue;
                }
                protect = _retirementProtection.Contains(parent) || _retirementProtection.Contains(child) ||
                    !EntityManager.System<SpaceChunks.SpaceChunkSystem>().CanRetireBranch(removal.Root, child);
            }
            catch (Exception ex)
            {
                DeferOrCancelCargo(removal, "branch_check_failed: " + ex.Message);
                continue;
            }
            if (protect)
            {
                DeferOrCancelCargo(removal, "protected_branch_or_linked_grid");
                continue;
            }

            var finalizingGrid = child == parent && (HasComp<MapGridComponent>(child) || HasComp<MapComponent>(child));
            var before = System.Diagnostics.Stopwatch.GetTimestamp();
            // Only this hull was appraised. A split fragment has its own
            // inactivity clock, docking state, claim flags and cargo.
            if (removal.AutomaticGrid && child == removal.Root)
                EntityManager.System<Content.Server._NF.Shipyard.Systems.ShipyardSystem>().DetachShuttleFragments(child);
            if (!removal.WaitRecorded)
            {
                if (removal.CleanupCategory is { } category && removal.Branches == 0)
                    CleanupCounters(category).RecordWait(_timing.RealTime - removal.CleanupRequested);
                metrics.RecordWait(_timing.RealTime - removal.Entered);
                removal.WaitRecorded = true;
            }
            var deletedBefore = metrics.DeletedEntities;
            _deleting = metrics;
            if (removal.DefeatedDrone) DeletingDroneBranch = child;
            try { DeleteBranch(child); }
            catch (Exception ex) when (removal.Cargo is { Pending.Count: > 0 })
            {
                // A teardown callback can fail after consuming a descendant.
                // Never restore items into a hull we have already dismantled.
                if (TerminatingOrDeleted(child) || metrics.DeletedEntities > deletedBefore)
                    removal.Branches++;
                Log.Error($"Failed to retire {child} from {removal.Root}: {ex}");
                CancelAutomaticRemoval(removal);
                continue;
            }
            finally { _deleting = null; DeletingDroneBranch = null; }
            if (removal.Cargo is { Pending.Count: > 0 } && !TerminatingOrDeleted(child))
            {
                if (metrics.DeletedEntities > deletedBefore) removal.Branches++;
                CancelAutomaticRemoval(removal);
                continue;
            }
            if (child == parent && removal.Parents.Count > 0 && removal.Parents.Peek() == parent)
                removal.Parents.Pop();
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            removal.MaximumMs = Math.Max(removal.MaximumMs, elapsed);
            removal.Branches++;
            DeletedBranches++;
            metrics.Branches++;
            // A station-sized root can take thousands of ticks to drain. Preserve its
            // traversal stack but give other roots in the same lane a turn.
            if (++removal.Quantum >= BranchQuantum && !TerminatingOrDeleted(removal.Root))
            {
                removal.Quantum = 0;
                var node = _roots[removal.Root];
                var lane = node.List!;
                lane.Remove(node);
                MakeReady(node);
            }
            if (elapsed >= 33.33) Log.Warning($"Slow map deletion branch: root={removal.Root} entity={child} elapsed_ms={elapsed:F2}");
            // Only verified small, non-urgent roots can share a finalization
            // slice. Normal maps, nested grids and overload retain the old cap.
            if (!finalizingGrid) continue;
            if (emptyStage)
            {
                if (++emptyStages >= MaxEmptyStagesPerUpdate) break;
                continue;
            }
            if (!SplitQueuesEnabled || removal.Priority || !removal.SmallGrid || child != removal.Root ||
                removal.Branches > SmallChildLimit + 1 || ++smallFinalizations >= MaxSmallFinalizations ||
                adaptive.Level > 0 || !adaptive.BackgroundWork.HasBatchHeadroom || adaptive.TickWorkMs >= 1000.0 / 30 - 2 ||
                deadline - System.Diagnostics.Stopwatch.GetTimestamp() < System.Diagnostics.Stopwatch.Frequency / 4000)
                break;
        }
    }

    private void RemoveHead(Removal removal, bool completed = false)
    {
        if (removal.CleanupCategory is { } category)
        {
            var counters = CleanupCounters(category);
            if (completed) counters.Completed++;
            else counters.Cancelled++;
        }
        var node = _roots[removal.Root];
        node.List!.Remove(node);
        _roots.Remove(removal.Root);
        var metrics = _lanes[(int)removal.Kind];
        LeaveLane(removal, metrics);
        if (_deferredRoots.Remove(removal.Root)) metrics.Deferred--;
        if (completed) metrics.Completed++;
        else metrics.Cancelled++;
        if (_indexedRoot == removal.Root || _roots.Count == 0) ClearRetirementIndex();
        if (_roots.Count == 0)
        {
            _promotions.Clear();
            _mixedSteps = 0;
            _stageSteps = 0;
            _policy.Reset();
        }
    }

    private void CancelAutomaticRemoval(Removal removal)
    {
        if (removal.Cargo is { Pending.Count: > 0 } cargo)
        {
            cargo.Cancelling = true;
            return;
        }
        _lanes[(int)removal.Kind].Block(removal.NewCargo ? "new_cargo" : "automatic_revalidation");
        RemoveHead(removal);
        if (removal.DestinationWasEnabled && TryComp<FTLDestinationComponent>(removal.Root, out var destination))
        {
            destination.Enabled = true;
            Dirty(removal.Root, destination);
        }
    }

    private bool StillAbandoned(Removal removal)
    {
        var uid = removal.Root;
        // The appraisal becomes stale on an incoming subtree even after the
        // first quantum. IgnorePrice never grants permission to destroy it.
        if (removal.NewCargo) return false;
        if (removal.WorldDebris != null)
        {
            var debris = EntityManager.System<WorldDebrisCleanupSystem>();
            return debris.CanContinue(uid, beforeFirstBranch: removal.Branches == 0, managerTimer: removal.ManagerTimer) &&
                (removal.ManagerTimer is not WorldDebrisCleanupComponent timer || removal.Branches != 0 ||
                    debris.Kind(uid, timer) == removal.WorldDebris);
        }
        if (removal.DefeatedDrone)
            return EntityManager.System<AgeCleanupSystem>().CanContinueDroneCleanup(uid, false, removal.ManagerTimer);
        return !(removal.Branches == 0 && EntityManager.System<AgeCleanupSystem>().UsesDroneCleanup(uid)) &&
            EntityManager.System<GridCleanupSystem>().CanContinueGridCleanup(uid, removal.Branches == 0);
    }

    private bool CancelClaimedDispatchRetirement(Removal removal)
    {
        if (!removal.UnclaimedExpedition || removal.Branches != 0 || !TryComp<SalvageExpeditionComponent>(removal.Root, out var expedition))
            return false;

        var claimed = expedition.DispatchExpiresAt == null;
        var bodies = AllEntityQuery<MindContainerComponent, TransformComponent>();
        while (!claimed && bodies.MoveNext(out var body, out var mind, out var transform))
            claimed = mind.HasMind && !HasComp<Content.Shared.Ghost.GhostComponent>(body) && transform.MapUid == removal.Root;

        var inbound = false;
        var flights = AllEntityQuery<FTLComponent>();
        while (!claimed && !inbound && flights.MoveNext(out var flight))
            inbound = flight.State is (FTLState.Starting or FTLState.Travelling or FTLState.Arriving) &&
                !TerminatingOrDeleted(flight.TargetCoordinates.EntityId) &&
                _transform.GetMap(flight.TargetCoordinates) == removal.Root;
        if (!claimed && !inbound) return false;

        expedition.DispatchExpiresAt = claimed ? null : _timing.CurTime + TimeSpan.FromMinutes(5);
        Dirty(removal.Root, expedition);
        _lanes[(int)removal.Kind].Block(claimed ? "claimed_dispatch" : "inbound_flight");
        RemoveHead(removal);
        if (claimed && TryComp<MapComponent>(removal.Root, out var map))
            _maps.SetPaused(map.MapId, false);
        if (claimed && removal.DestinationWasEnabled && TryComp<FTLDestinationComponent>(removal.Root, out var destination))
        {
            destination.Enabled = true;
            Dirty(removal.Root, destination);
        }
        Log.Warning($"Cancelled stale unclaimed expedition retirement: root={removal.Root} claimed={claimed} inbound={inbound} removed_branches={removal.Branches}");
        return true;
    }

    public override void Shutdown()
    {
        EntityManager.ComponentAdded -= OnProtectionAdded;
        EntityManager.EntityDeleted -= CountRetiredEntity;
        ClearRetirementIndex();
        // Shutdown has no tick budget; normal recursive deletion completes any outstanding requests.
        foreach (var root in _roots.Keys.ToArray()) DeleteBranch(root);
        foreach (var lane in _lanes)
        {
            lane.Ready.Clear();
            lane.Pending.Clear();
            lane.Reserved.Clear();
            lane.Aging = null;
        }
        _promotions.Clear();
        _waiting.Clear(); _priorityRetries.Clear(); _roots.Clear(); _deferredRoots.Clear();
        base.Shutdown();
    }
}
