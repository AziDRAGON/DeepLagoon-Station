using System;
using System.Linq;
using Content.Server._Crescent.Hardpoint;
using Content.Shared._Crescent.Hardpoints;
using Content.Shared._Mono.ShipRepair.Components;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Mono.ShipRepair;

public sealed partial class ShipRepairSystem
{
    protected override IDisposable BeginOriginalLookup()
        => EntityManager.System<ShipRepairLineageSystem>().BeginOriginalLookup();

    protected override bool CanReconstruct(ShipRepairEntitySpecifier spec)
        => EntityManager.System<ShipRepairLineageSystem>().Bind(spec);

    protected override bool TryGetOriginal(ShipRepairEntitySpecifier spec, out EntityUid original)
        => EntityManager.System<ShipRepairLineageSystem>().TryFindCurrent(spec, out original);

    protected override bool TryReconstructEntity(EntityUid grid, ShipRepairEntitySpecifier spec, EntProtoId prototype,
        out EntityUid entity, out string error)
        => EntityManager.System<ShipRepairLineageSystem>().TryReconstruct(grid, spec, prototype, out entity, out error);

    protected override void OnRepairFragmentReturned(EntityUid grid, EntityUid original)
        => EntityManager.System<ShipRepairLineageSystem>().OnRepairFragmentReturned(grid, original);

    internal void RestoreMountLink(EntityUid gridUid, EntityUid mountUid)
    {
        if (!TryComp<HardpointComponent>(mountUid, out var mount) || mount.anchoring != null ||
            TerminatingOrDeleted(mountUid) || EntityManager.IsQueuedForDeletion(mountUid) ||
            !TryComp<MapGridComponent>(gridUid, out var grid) || !TryComp<ShipRepairDataComponent>(gridUid, out var data))
            return;

        var transform = Transform(mountUid);
        if (!transform.Anchored || transform.GridUid != gridUid)
            return;

        var tile = _map.LocalToTile(gridUid, grid, transform.Coordinates);
        if (!TryGetChunk(data, tile, out var chunk))
            return;

        var lineages = EntityManager.System<ShipRepairLineageSystem>();
        var hardpoints = EntityManager.System<HardpointSystem>();
        foreach (var uid in _map.GetAnchoredEntities((gridUid, grid), tile))
        {
            if (!TryComp<HardpointAnchorableOnlyComponent>(uid, out var equipment) || equipment.anchoredTo != null ||
                TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) ||
                !TryComp<ShipRepairOriginComponent>(uid, out var origin) || origin.Identity == Guid.Empty || lineages.IsObsolete(origin))
                continue;

            if (chunk.Entities.Values.Any(spec => spec.RepairLineage == origin.Identity && IsAtRepairLocation(uid, gridUid, spec)) &&
                hardpoints.TryAnchorToHardpoint(uid, equipment, mountUid))
                return;
        }
    }
}
