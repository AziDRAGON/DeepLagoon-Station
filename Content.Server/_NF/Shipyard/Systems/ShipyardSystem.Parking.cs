using System.Linq;
using Content.Shared._Mono.Ships.Components;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Maps;
using Content.Shared.Shuttles.Components;
using Content.Server.Shuttles.Components;
using Content.Server.StationEvents.Components;

namespace Content.Server._NF.Shipyard.Systems;

public sealed partial class ShipyardSystem
{
    // A sale or a parking snapshot covers only the hull itself. A split grid may
    // already be in tow elsewhere, complete with cargo and a different owner.
    // Remove the master while it is still alive to suppress the deletion cascade.
    internal void DetachShuttleFragments(EntityUid grid)
    {
        if (!TryComp<LinkedLifecycleGridParentComponent>(grid, out var parent))
            return;

        foreach (var fragment in parent.LinkedEntities)
        {
            if (!TerminatingOrDeleted(fragment) &&
                TryComp<LinkedLifecycleGridChildComponent>(fragment, out var link) && link.LinkedUid == grid)
                RemComp<LinkedLifecycleGridChildComponent>(fragment);
        }

        RemComp<LinkedLifecycleGridParentComponent>(grid);
    }

    /// <summary>Apply a restored voucher's sale/storage restrictions before its publication tick.</summary>
    public void MarkParkingVoucher(EntityUid grid, EntityUid card)
    {
        foreach (var target in new[] { grid, card })
        {
            var deed = EnsureComp<ShuttleDeedComponent>(target);
            deed.PurchasedWithVoucher = true;
            Dirty(target, deed);
        }
    }

    public int AppraiseParkedShuttle(EntityUid grid)
    {
        return (int) Math.Clamp(_pricing.AppraiseGrid(grid) * _baseSaleRate, 0, int.MaxValue);
    }

    /// <summary>Replace every reference to transient card/grid IDs when restoring a persistent vessel.</summary>
    public void BindParkingDeed(EntityUid grid, EntityUid card, string name, string owner)
    {
        foreach (var target in new[] { grid, card })
        {
            var deed = EnsureComp<ShuttleDeedComponent>(target);
            AssignShuttleDeedProperties(deed, grid, name, owner, false, null);
            deed.DeedHolder = card;
            Dirty(target, deed);
        }
        var pending = new Stack<EntityUid>(); pending.Push(grid);
        while (pending.TryPop(out var entity))
        {
            var children = Transform(entity).ChildEnumerator;
            while (children.MoveNext(out var child)) pending.Push(child);
            if (!HasComp<ShuttleConsoleComponent>(entity)) continue;
            var lockComp = EnsureComp<ShuttleConsoleLockComponent>(entity);
            _shuttleConsoleLock.SetShuttleId(entity, grid.ToString(), lockComp);
        }
        AddShipAccessToEntities(grid);
        EnsureComp<LinkedLifecycleGridParentComponent>(grid);
        _metaData.SetEntityName(grid, name);
    }
    /// <summary>Call only after arrival on the public sector map; station initialization registers an FTL destination.</summary>
    public void RegisterParkingStation(EntityUid grid)
    {
        if (TryComp<VesselComponent>(grid, out var vessel) && _prototypeManager.TryIndex<GameMapPrototype>(vessel.VesselId.Id, out var map)
            && map.Stations.TryGetValue(vessel.VesselId.Id, out var station))
            _station.InitializeNewStation(station, [grid], Name(grid));
    }
}
