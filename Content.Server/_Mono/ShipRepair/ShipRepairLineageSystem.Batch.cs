using System.Linq;
using Content.Server._Crescent.Hardpoint;
using Content.Shared._Crescent.Hardpoints;
using Content.Shared._Mono.ShipRepair.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Network;

namespace Content.Server._Mono.ShipRepair;

public sealed partial class ShipRepairLineageSystem
{
    // Parallel repairs can finish in either order. MapInit already handles mount-first.
    private void RestoreMountLink(Replacement entry)
    {
        if (!TryComp<HardpointComponent>(entry.Entity, out var mount) || mount.anchoring != null ||
            !TryComp<MapGridComponent>(entry.Grid, out var grid))
            return;

        var maps = EntityManager.System<SharedMapSystem>();
        foreach (var uid in maps.GetAnchoredEntities(entry.Grid, grid, Transform(entry.Entity).Coordinates))
        {
            if (TryComp<HardpointAnchorableOnlyComponent>(uid, out var equipment) && equipment.anchoredTo == null &&
                TryComp<ShipRepairOriginComponent>(uid, out var origin) && origin.Restored &&
                EntityManager.System<HardpointSystem>().TryAnchorToHardpoint(uid, equipment))
                break;
        }
    }

    internal sealed record Replacement(EntityUid Entity, Guid Identity, long PreviousGeneration,
        ShipRepairEntitySpecifier Specifier, NetEntity? PreviousReference, EntityUid Grid,
        ShipRepairAuditContext Audit, string PreviousDescription);

    /// <summary>Prepares every object before durably replacing any original. Disposing an uncommitted plan rolls it back.</summary>
    public sealed class ReconstructionBatch : IDisposable
    {
        private readonly ShipRepairLineageSystem _owner;
        internal readonly List<Replacement> Entries = new();
        private bool _committed;
        internal ReconstructionBatch(ShipRepairLineageSystem owner) => _owner = owner;

        public void Commit()
        {
            if (_committed) throw new InvalidOperationException("Repair batch already committed.");
            if (Entries.Count == 0) { _committed = true; return; }
            foreach (var entry in Entries)
                if (_owner.TerminatingOrDeleted(entry.Entity) || _owner.EntityManager.IsQueuedForDeletion(entry.Entity) ||
                    !_owner.TryComp<ShipRepairOriginComponent>(entry.Entity, out var prepared) ||
                    prepared.Identity != entry.Identity || prepared.Generation != entry.PreviousGeneration + 1)
                    throw new InvalidOperationException("A prepared repair entity disappeared before commit.");
            _owner._store!.Advance(Entries.ToDictionary(e => e.Identity, e => e.PreviousGeneration));
            _committed = true;
            foreach (var entry in Entries)
            {
                _owner._generations[entry.Identity] = checked(entry.PreviousGeneration + 1);
                entry.Specifier.OriginalEntity = _owner.GetNetEntity(entry.Entity);
                _owner.EntityManager.System<ShipRepairAuditSystem>().Write("entity-restored", entry.Grid, entry.Entity,
                    $"lineage={entry.Identity} generation_before={entry.PreviousGeneration} generation_after={entry.PreviousGeneration + 1} " +
                    $"previous_reference={entry.PreviousReference} previous=[{entry.PreviousDescription}] blueprint_position={entry.Specifier.LocalPosition}", entry.Audit);
            }
            // The journal is authoritative before deleting old objects, including their ammunition and contents.
            foreach (var entry in Entries)
            {
                if (!_owner._instances.TryGetValue(entry.Identity, out var instances)) continue;
                foreach (var uid in instances.ToArray())
                {
                    if (uid == entry.Entity || _owner.TerminatingOrDeleted(uid) ||
                        !_owner.TryComp<ShipRepairOriginComponent>(uid, out var origin) || !_owner.IsObsolete(origin)) continue;
                    try { _owner.DeleteObsolete(uid, origin, "replaced-by-repair", entry.Audit); }
                    catch (Exception error)
                    {
                        _owner.QueueCheck(uid);
                        _owner.EntityManager.System<ShipRepairAuditSystem>().Write("obsolete-deletion-deferred", entry.Grid, uid,
                            $"lineage={entry.Identity} reason={ShipRepairAuditSystem.Quote(error.Message)}", entry.Audit);
                        _owner.Log.Warning($"Obsolete repair object {uid} removal deferred: {error.Message}");
                    }
                }
            }

            // Do not change existing links while a batch can still roll back.
            foreach (var entry in Entries)
                _owner.RestoreMountLink(entry);
        }

        public void Dispose()
        {
            if (!_committed)
                foreach (var entry in Entries)
                {
                    entry.Specifier.OriginalEntity = entry.PreviousReference;
                    if (!_owner.TerminatingOrDeleted(entry.Entity)) _owner.Del(entry.Entity);
                }
            if (_owner._batch == this) _owner._batch = null;
        }
    }
}
