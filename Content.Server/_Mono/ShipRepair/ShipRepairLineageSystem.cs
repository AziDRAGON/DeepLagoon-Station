using System.IO;
using System.Linq;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Shared._Mono.ShipRepair;
using Content.Shared._Mono.ShipRepair.Components;
using Content.Shared.Interaction.Events;
using Robust.Shared.ContentPack;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server._Mono.ShipRepair;

/// <summary>One current generation per equipment lineage, including objects in unloaded snapshots.</summary>
public sealed partial class ShipRepairLineageSystem : EntitySystem
{
    [Dependency] private IResourceManager _resources = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    private ShipRepairLineageStore? _store;
    private Dictionary<Guid, long> _generations = new();
    private readonly Dictionary<Guid, HashSet<EntityUid>> _instances = new();
    private readonly HashSet<EntityUid> _pending = new();
    private readonly HashSet<EntityUid> _pausedPending = new();
    private readonly Queue<EntityUid> _pendingQueue = new();
    private ReconstructionBatch? _batch;
    private int _lookupDepth;
    private Dictionary<Guid, List<EntityUid>>? _legacyLookup;
    /// <summary>Full legacy scans, for diagnosing expensive repair queries.</summary>
    public long LegacyLookupScans { get; private set; }

    public override void Initialize()
    {
        try
        {
            _store = new ShipRepairLineageStore(_resources.UserData.RootDir is { } root
                ? Path.Combine(root, "ship-repair-lineages.db") : ":memory:");
            _generations = _store.Read();
        }
        catch (Exception error) { _store?.Dispose(); _store = null; Log.Warning($"Ship repair tracking unavailable: {error.Message}"); }
        SubscribeLocalEvent<ShipRepairOriginComponent, ComponentStartup>((uid, component, _) => Remember(uid, component));
        SubscribeLocalEvent<ParkingOriginalComponent, ComponentStartup>((_, _, _) => _legacyLookup = null);
        SubscribeLocalEvent<ParkingOriginalComponent, ComponentShutdown>((_, _, _) => _legacyLookup = null);
        SubscribeLocalEvent<ShipRepairOriginComponent, ComponentShutdown>((uid, component, _) =>
        {
            if (_instances.TryGetValue(component.Identity, out var set) && set.Remove(uid) && set.Count == 0)
                _instances.Remove(component.Identity);
            _pending.Remove(uid);
            _pausedPending.Remove(uid);
        });
        SubscribeLocalEvent<ShipRepairOriginComponent, EntityPausedEvent>((Entity<ShipRepairOriginComponent> entity, ref EntityPausedEvent _) =>
        {
            if (_pending.Remove(entity.Owner)) _pausedPending.Add(entity.Owner);
        });
        SubscribeLocalEvent<ShipRepairOriginComponent, EntityUnpausedEvent>(
            (Entity<ShipRepairOriginComponent> entity, ref EntityUnpausedEvent _) =>
            {
                if (_pausedPending.Remove(entity.Owner)) QueueCheck(entity.Owner);
            });
        SubscribeLocalEvent<ShipRepairOriginComponent, GettingInteractedWithAttemptEvent>(
            (Entity<ShipRepairOriginComponent> entity, ref GettingInteractedWithAttemptEvent args) =>
            { if (IsObsolete(entity.Comp)) args.Cancelled = true; });
        SubscribeLocalEvent<ShipRepairOriginComponent, GettingUsedAttemptEvent>(
            (_, component, args) => { if (IsObsolete(component)) args.Cancel(); });
    }

    public override void Shutdown()
    {
        _store?.Dispose();
        base.Shutdown();
    }

    public long Generation(Guid identity) => _generations.GetValueOrDefault(identity);

    /// <summary>Call on the game thread before preparing a compensation snapshot off-thread.</summary>
    public IReadOnlyDictionary<Guid, long>? SnapshotGenerations() =>
        _store == null ? null : new Dictionary<Guid, long>(_generations);

    /// <summary>A legitimate prototype replacement during parking normalization preserves the same physical lineage.</summary>
    public void TransferOrigin(EntityUid old, EntityUid replacement)
    {
        if (!TryComp<ShipRepairOriginComponent>(old, out var previous) || previous.Identity == Guid.Empty) return;
        var current = EnsureComp<ShipRepairOriginComponent>(replacement);
        current.Identity = previous.Identity; current.Generation = previous.Generation; current.Restored = previous.Restored;
        Dirty(replacement, current); Remember(replacement, current);
    }
    public bool IsObsolete(ShipRepairOriginComponent origin) => _store != null && origin.Identity != Guid.Empty &&
        origin.Generation != Generation(origin.Identity);

    private void Remember(EntityUid uid, ShipRepairOriginComponent component)
    {
        if (component.Identity == Guid.Empty) return;
        if (!_instances.TryGetValue(component.Identity, out var set)) _instances[component.Identity] = set = new();
        set.Add(uid);
        QueueCheck(uid);
    }

    private void QueueCheck(EntityUid uid)
    {
        if (MetaData(uid).EntityPaused) { _pausedPending.Add(uid); return; }
        if (_pending.Add(uid)) _pendingQueue.Enqueue(uid);
    }

    private ShipRepairOriginComponent Identify(EntityUid uid, Guid seed = default)
    {
        var origin = EnsureComp<ShipRepairOriginComponent>(uid);
        if (origin.Identity == Guid.Empty)
        {
            if (seed == Guid.Empty && TryComp<ParkingOriginalComponent>(uid, out var legacy)) seed = legacy.Identity;
            origin.Identity = seed == Guid.Empty ? Guid.NewGuid() : seed;
            // An unversioned legacy original is generation zero, never the latest replacement by assumption.
            origin.Generation = 0;
            Dirty(uid, origin);
        }
        Remember(uid, origin);
        return origin;
    }

    public bool Bind(ShipRepairEntitySpecifier spec)
    {
        if (spec.RepairLineage != Guid.Empty)
        {
            // Older/admin-created originals may have a blueprint identity but no marker.
            // Repair the physical end of the link before it can enter an unloaded snapshot.
            if (spec.OriginalEntity is { } reference && TryGetEntity(reference, out var original) &&
                original is { } entity && !TerminatingOrDeleted(entity) &&
                (!TryComp<ShipRepairOriginComponent>(entity, out var origin) || origin.Identity == Guid.Empty))
                Identify(entity, spec.RepairLineage);
            return true;
        }
        if (spec.OriginalEntity is { } net && TryGetEntity(net, out var found) && found is { } uid && !TerminatingOrDeleted(uid))
            spec.RepairLineage = Identify(uid, spec.ParkingOriginalIdentity).Identity;
        else if (spec.ParkingOriginalIdentity != Guid.Empty)
            spec.RepairLineage = spec.ParkingOriginalIdentity;
        return spec.RepairLineage != Guid.Empty;
    }

    /// <summary>Bind legacy originals while their live blueprint references still resolve.</summary>
    public IEnumerable<bool> BindStorageOriginsSteps(IReadOnlyCollection<EntityUid> graph)
    {
        var untracked = graph.Where(uid => HasComp<ShipRepairableComponent>(uid) &&
            (!TryComp<ShipRepairOriginComponent>(uid, out var origin) || origin.Identity == Guid.Empty)).ToHashSet();
        if (untracked.Count == 0) yield break;
        // Include paused ships. A stolen original may have left its source grid long ago.
        foreach (var blueprint in EntityQuery<ShipRepairDataComponent>(true).ToArray())
        {
            foreach (var spec in blueprint.Chunks.Values.SelectMany(chunk => chunk.Entities.Values))
            {
                if (spec.OriginalEntity is { } reference && TryGetEntity(reference, out var original) &&
                    original is { } entity && untracked.Contains(entity))
                {
                    if (!Bind(spec) || Comp<ShipRepairOriginComponent>(entity).Identity != spec.RepairLineage)
                        throw new InvalidOperationException(Loc.GetString("ship-repair-lineage-conflict"));
                    Dirty(blueprint.Owner, blueprint);
                }
                yield return true;
            }
        }
    }

    public void BindBlueprint(EntityUid uid)
    {
        if (!TryComp<ShipRepairDataComponent>(uid, out var data)) return;
        foreach (var spec in data.Chunks.Values.SelectMany(c => c.Entities.Values)) Bind(spec);
        Dirty(uid, data);
    }

    private bool Published(EntityUid uid) => !TerminatingOrDeleted(uid) && !MetaData(uid).EntityPaused &&
        !HasComp<ParkingStagingSnapshotComponent>(Transform(uid).GridUid) &&
        !HasComp<ParkingStagingSnapshotComponent>(Transform(uid).MapUid);

    public bool TryFindCurrent(ShipRepairEntitySpecifier spec, out EntityUid uid)
    {
        uid = default;
        if (!Bind(spec)) return false;
        if (TryFindIndexed(spec.RepairLineage, out uid)) return true;
        // This is also the migration route for originals whose first snapshot predates lineage components.
        var lookup = _lookupDepth > 0 ? _legacyLookup ??= BuildLegacyLookup() : BuildLegacyLookup();
        if (lookup.TryGetValue(spec.RepairLineage, out var candidates))
            foreach (var candidate in candidates)
                if (!TerminatingOrDeleted(candidate) && TryComp<ParkingOriginalComponent>(candidate, out var original) &&
                    original.Identity == spec.RepairLineage) Identify(candidate, original.Identity);
        return TryFindIndexed(spec.RepairLineage, out uid);
    }

    /// <summary>
    /// Share a legacy index within one synchronous repair-list calculation, including missing originals.
    /// Discard it afterwards so later restoration, deletion and lineage changes are visible immediately.
    /// </summary>
    public IDisposable BeginOriginalLookup() => new OriginalLookup(this);

    private Dictionary<Guid, List<EntityUid>> BuildLegacyLookup()
    {
        LegacyLookupScans++;
        var lookup = new Dictionary<Guid, List<EntityUid>>();
        var legacy = EntityQueryEnumerator<ParkingOriginalComponent>();
        while (legacy.MoveNext(out var candidate, out var original))
        {
            if (original.Identity == Guid.Empty || TerminatingOrDeleted(candidate)) continue;
            if (!lookup.TryGetValue(original.Identity, out var candidates)) lookup[original.Identity] = candidates = new();
            candidates.Add(candidate);
        }
        return lookup;
    }

    private sealed class OriginalLookup : IDisposable
    {
        private ShipRepairLineageSystem? _owner;
        public OriginalLookup(ShipRepairLineageSystem owner) { _owner = owner; owner._lookupDepth++; }
        public void Dispose()
        {
            if (_owner is not { } owner) return;
            _owner = null;
            if (--owner._lookupDepth == 0) owner._legacyLookup = null;
        }
    }

    private bool TryFindIndexed(Guid identity, out EntityUid uid)
    {
        uid = default;
        if (!_instances.TryGetValue(identity, out var instances)) return false;
        foreach (var candidate in instances)
        {
            if (!Published(candidate) || !TryComp<ShipRepairOriginComponent>(candidate, out var origin) || IsObsolete(origin)) continue;
            if (_batch?.Entries.Any(entry => entry.Entity == candidate) == true) continue;
            uid = candidate;
            return true;
        }
        return false;
    }

    /// <summary>Run after deserialization/normalization and before a loaded graph can be published.</summary>
    public int PurgeObsolete(EntityUid root)
    {
        var removed = 0;
        foreach (var _ in PurgeObsoleteSteps(root, count => removed = count)) { }
        return removed;
    }

    public IEnumerable<bool> PurgeObsoleteSteps(EntityUid root, Action<int>? completed = null,
        ShipRepairAuditContext? auditContext = null)
    {
        if (_store == null) throw new InvalidOperationException(Loc.GetString("ship-repair-lineage-unavailable"));
        var removed = 0;
        var pending = new Stack<EntityUid>(); pending.Push(root);
        while (pending.TryPop(out var uid))
        {
            if (TerminatingOrDeleted(uid)) continue;
            BindBlueprint(uid);
            if (TryComp<ParkingOriginalComponent>(uid, out var legacy) && legacy.Identity != Guid.Empty) Identify(uid, legacy.Identity);
            if (TryComp<ShipRepairOriginComponent>(uid, out var origin))
            {
                Remember(uid, origin);
                if (IsObsolete(origin))
                {
                    DeleteObsolete(uid, origin, "obsolete-snapshot", auditContext ?? new("snapshot-load"));
                    removed++; yield return true; continue;
                }
            }
            var children = Transform(uid).ChildEnumerator;
            while (children.MoveNext(out var child)) pending.Push(child);
            yield return true;
        }
        completed?.Invoke(removed);
    }

    public override void Update(float frameTime)
    {
        // Incremental loaders keep their graphs paused. Their explicit publication gates perform the purge.
        // Paused snapshots are checked by their publication gate or the unpause event.
        // Do not copy/visit every paused descendant on every simulation tick.
        var count = Math.Min(128, _pendingQueue.Count);
        for (var i = 0; i < count && _pendingQueue.TryDequeue(out var uid); i++)
        {
            if (!_pending.Remove(uid) || TerminatingOrDeleted(uid)) continue;
            if (MetaData(uid).EntityPaused) { _pausedPending.Add(uid); continue; }
            if (TryComp<ShipRepairOriginComponent>(uid, out var origin) && IsObsolete(origin))
                DeleteObsolete(uid, origin, "obsolete-live-instance", new("background-check"));
        }
    }

    public ReconstructionBatch BeginBatch()
    {
        if (_batch != null) throw new InvalidOperationException("A repair batch is already active.");
        return _batch = new ReconstructionBatch(this);
    }

    public bool TryReconstruct(EntityUid grid, ShipRepairEntitySpecifier spec, EntProtoId prototype,
        out EntityUid entity, out string error)
    {
        entity = default; error = "ship-repair-lineage-unavailable";
        if (_store == null) return false;
        if (!Bind(spec)) { error = "ship-repair-lineage-unknown"; return false; }
        using var implicitBatch = _batch == null ? BeginBatch() : null;
        var batch = _batch!;
        if (batch.Entries.Any(e => e.Identity == spec.RepairLineage)) { error = "ship-repair-lineage-conflict"; return false; }
        try
        {
            var generation = Generation(spec.RepairLineage);
            var created = Spawn(prototype, new EntityCoordinates(grid, spec.LocalPosition));
            try
            {
                _transform.SetLocalRotation(created, spec.Rotation);
                var origin = EnsureComp<ShipRepairOriginComponent>(created);
                origin.Identity = spec.RepairLineage; origin.Generation = checked(generation + 1); origin.Restored = true;
                Dirty(created, origin); Remember(created, origin);
                var audit = EntityManager.System<ShipRepairAuditSystem>();
                var previous = spec.OriginalEntity is { } reference && TryGetEntity(reference, out var old) ? old : null;
                batch.Entries.Add(new(created, origin.Identity, generation, spec, spec.OriginalEntity, grid,
                    audit.Current ?? new("internal"), audit.Describe(previous)));
            }
            catch { Del(created); throw; }
            if (implicitBatch != null) implicitBatch.Commit();
            entity = created;
            return true;
        }
        catch (Exception failure)
        {
            EntityManager.System<ShipRepairAuditSystem>().Write("reconstruction-failed", grid, null,
                $"prototype={prototype} lineage={spec.RepairLineage} reason={ShipRepairAuditSystem.Quote(failure.Message)}");
            Log.Warning($"Equipment reconstruction rejected: {failure.Message}");
            return false;
        }
    }

    private void DeleteObsolete(EntityUid uid, ShipRepairOriginComponent origin, string reason, ShipRepairAuditContext context)
    {
        var audit = EntityManager.System<ShipRepairAuditSystem>();
        var description = audit.Describe(uid);
        var grid = Transform(uid).GridUid;
        var identity = origin.Identity;
        var generation = origin.Generation;
        Del(uid);
        audit.Write("obsolete-deleted", grid, uid,
            $"deleted=[{description}] lineage={identity} obsolete_generation={generation} current_generation={Generation(identity)} reason={reason} contents=deleted-with-parent", context);
    }
}
