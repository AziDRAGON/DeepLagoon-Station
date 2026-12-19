using Content.Server._DeepLagoon.Cleanup;
using Content.Server._DeepLagoon.Performance;
using Content.Server.Cargo.Systems;
using Content.Shared.GameTicking;
using Robust.Shared.Timing;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Content.Server._Mono.Cleanup;

public sealed partial class GridCleanupSystem
{
    [Dependency] private IGameTiming _appraisalTiming = default!;
    [Dependency] private SharedTransformSystem _appraisalTransform = default!;
    private readonly Queue<EntityUid> _appraisalQueue = new();
    private readonly HashSet<EntityUid> _queuedAppraisals = new();
    private CleanupAppraisal? _appraisal;

    private sealed class CleanupAppraisal(EntityUid grid, uint started)
    {
        public readonly EntityUid Grid = grid;
        public readonly uint Started = started;
        public readonly HashSet<EntityUid> Visited = new();
        public IEnumerator<bool> Steps = default!;
        public bool Invalidated;
        public double Price;
    }

    private void InitializeAppraisal()
    {
        SubscribeLocalEvent<RoundRestartCleanupEvent>(OnAppraisalRoundCleanup);
        EntityManager.EntityDirtied += AppraisalEntityDirtied;
        EntityManager.ComponentAdded += AppraisalComponentAdded;
        EntityManager.ComponentRemoved += AppraisalComponentRemoved;
        _appraisalTransform.OnGlobalMoveEvent += AppraisalEntityMoved;
    }

    public override void Shutdown()
    {
        EntityManager.EntityDirtied -= AppraisalEntityDirtied;
        EntityManager.ComponentAdded -= AppraisalComponentAdded;
        EntityManager.ComponentRemoved -= AppraisalComponentRemoved;
        _appraisalTransform.OnGlobalMoveEvent -= AppraisalEntityMoved;
        ClearAppraisals();
        base.Shutdown();
    }

    private void OnAppraisalRoundCleanup(RoundRestartCleanupEvent args) => ClearAppraisals();

    private void ClearAppraisals()
    {
        _appraisal?.Steps.Dispose();
        _appraisal = null;
        _appraisalQueue.Clear();
        _queuedAppraisals.Clear();
    }

    protected override void ProcessCleanupCandidate(EntityUid uid)
    {
        if (_appraisal?.Grid != uid && _queuedAppraisals.Add(uid))
            _appraisalQueue.Enqueue(uid);
    }

    public override void Update(float frameTime)
    {
        using var slice = EntityManager.System<AdaptiveLoadSystem>().BackgroundWork.Acquire(AdaptiveWorkKind.Appraisal, .001);
        if (!slice.Granted) return;
        var deadline = slice.Deadline;
        var remaining = 512;
        UpdatePeriodicCleanup(frameTime, ref remaining, deadline);
        while (remaining-- > 0 && Stopwatch.GetTimestamp() < deadline)
        {
            if (_appraisal is not { } work)
            {
                if (!_appraisalQueue.TryDequeue(out var uid)) break;
                _queuedAppraisals.Remove(uid);
                if (TryComp<NpcDroneCleanupComponent>(uid, out var drone) && drone.Defeated)
                {
                    if (_ageCleanup.IsDue(uid)) CleanupEnt(uid);
                    continue;
                }
                if (!TryPrepareCleanup(uid, out var state, out var scale)) continue;
                if (state.IgnorePrice)
                {
                    if (AdvanceCleanupTimer(state, scale)) CleanupEnt(uid);
                    continue;
                }
                work = new CleanupAppraisal(uid, _appraisalTiming.CurTick.Value);
                work.Steps = _pricing.AppraiseGridSteps(uid, value => work.Price = value,
                    entity => AppraisalEntityStable(work, entity)).GetEnumerator();
                _appraisal = work;
            }
            if (work.Invalidated)
            {
                EndAppraisal();
                if (TryComp<MetaDataComponent>(work.Grid, out var retryMetadata) && !retryMetadata.EntityPaused &&
                    retryMetadata.EntityLifeStage < EntityLifeStage.Terminating && !EntityManager.IsQueuedForDeletion(work.Grid))
                    ProcessCleanupCandidate(work.Grid);
                continue;
            }
            if (!TryComp<MetaDataComponent>(work.Grid, out var metadata) ||
                metadata.EntityPaused || metadata.EntityLifeStage >= EntityLifeStage.Terminating || EntityManager.IsQueuedForDeletion(work.Grid))
            {
                EndAppraisal();
                continue;
            }
            try
            {
                if (work.Steps.MoveNext()) continue;
            }
            catch (AppraisalInvalidatedException)
            {
                EndAppraisal();
                if (TryComp<MetaDataComponent>(work.Grid, out var retryMetadata) &&
                    retryMetadata.EntityLifeStage < EntityLifeStage.Terminating &&
                    !EntityManager.IsQueuedForDeletion(work.Grid))
                    ProcessCleanupCandidate(work.Grid);

                // Retry on a later update; ordinary movement must not create errors or a hot retry loop.
                break;
            }
            catch (Exception error)
            {
                EndAppraisal();
                Log.Error($"Grid cleanup appraisal abandoned for {work.Grid}: {error}");
                continue;
            }
            EndAppraisal();
            if (work.Invalidated || !TryPrepareCleanup(work.Grid, out var current, out var currentScale)) continue;
            if (!current.IgnorePrice && work.Price > _maxValue)
                current.CleanupAccumulator = TimeSpan.Zero;
            else if (AdvanceCleanupTimer(current, currentScale))
                CleanupEnt(work.Grid);
        }
    }

    private bool AppraisalEntityStable(CleanupAppraisal work, EntityUid uid)
    {
        work.Visited.Add(uid);
        if (work.Invalidated || !TryComp<MetaDataComponent>(uid, out var metadata) ||
            metadata.EntityLifeStage >= EntityLifeStage.Terminating ||
            metadata.EntityLastModifiedTick.Value >= work.Started || EntityManager.IsQueuedForDeletion(uid))
        {
            work.Invalidated = true;
            return false;
        }
        return true;
    }

    private void EndAppraisal()
    {
        _appraisal!.Steps.Dispose();
        _appraisal = null;
    }

    private bool InAppraisal(EntityUid uid) => _appraisal is { } work &&
        (uid == work.Grid || work.Visited.Contains(uid) || CompOrNull<TransformComponent>(uid)?.GridUid == work.Grid);

    private void AppraisalEntityDirtied(Entity<MetaDataComponent> entity)
    {
        // Grid movement does not change the price of its contents. Proximity/power/IFF are rechecked at completion.
        if (_appraisal is { } work && entity.Owner != work.Grid && InAppraisal(entity.Owner))
            work.Invalidated = true;
    }

    private void AppraisalComponentAdded(AddedComponentEventArgs args)
    {
        if (_appraisal is { } work && InAppraisal(args.BaseArgs.Owner)) work.Invalidated = true;
    }

    private void AppraisalComponentRemoved(RemovedComponentEventArgs args)
    {
        if (_appraisal is { } work && InAppraisal(args.BaseArgs.Owner)) work.Invalidated = true;
    }

    private void AppraisalEntityMoved(ref MoveEvent args)
    {
        if (_appraisal is not { } work || !args.ParentChanged || args.Sender == work.Grid) return;
        bool FromGrid(EntityUid parent) => parent == work.Grid || CompOrNull<TransformComponent>(parent)?.GridUid == work.Grid;
        if (InAppraisal(args.Sender) || FromGrid(args.OldPosition.EntityId) || FromGrid(args.NewPosition.EntityId))
            work.Invalidated = true;
    }

    protected override bool QueueCleanupEntity(EntityUid uid)
    {
        var removals = EntityManager.System<StagedMapDeletionSystem>();
        return removals.QueueGridCleanup(uid);
    }
}
