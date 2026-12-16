using Content.Server._DeepLagoon.CrashRecovery;
using Content.Server._DeepLagoon.PersonalStorage;
using Content.Server._DeepLagoon.ShuttleParking;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Server._Mono.Cleanup;
using Content.Server._NF.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Shared._DeepLagoon.Apartments;
using Content.Shared._NF.Shipyard.Components;
using Content.Shared.Shuttles.Components;
using Content.Shared.Station.Components;
using Content.Shared.Weapons.Misc;
using Robust.Server.Physics;
using Robust.Shared.Map.Components;

namespace Content.Server._DeepLagoon.Cleanup;

public sealed partial class AgeCleanupSystem
{
    private bool HasShipClaim(EntityUid uid) => HasComp<ShipOwnershipComponent>(uid) ||
        HasComp<ParkingShuttleComponent>(uid) || HasComp<ParkingStagingSnapshotComponent>(uid) ||
        HasComp<RecoveryShipOwnerComponent>(uid) || HasComp<RecoveryShipIdentityComponent>(uid) ||
        HasComp<ShuttleDeedComponent>(uid);

    // Rechecked before each destructive branch. Keep these tests local to the
    // grid; staged retirement also checks occupants, inbound flights and links.
    internal bool IsUnclaimedCleanupGrid(EntityUid uid)
    {
        if (TerminatingOrDeleted(uid) || EntityManager.IsQueuedForDeletion(uid) ||
            !HasComp<MapGridComponent>(uid) || HasComp<MapComponent>(uid) ||
            !TryComp<TransformComponent>(uid, out var transform) || transform.MapUid is not { } map ||
            transform.ParentUid != map || HasComp<MapGridComponent>(map) ||
            HasComp<CleanupImmuneComponent>(uid) || HasComp<AdminCleanupProtectedComponent>(uid) ||
            HasComp<StationMemberComponent>(uid) || HasComp<ApartmentProtectedGridComponent>(uid) ||
            HasComp<ForceAnchorComponent>(uid) || HasComp<SpaceJunkExclusionComponent>(uid) ||
            HasShipClaim(uid) || HasComp<FTLComponent>(uid) ||
            HasComp<TetheredComponent>(uid) || HasPlayerTow(uid))
            return false;

        var ports = EntityManager.System<DockingSystem>().GetDockPorts(uid);
        for (var i = 0; i < ports.Count; i++)
            if (ports[i].Comp.DockedWith != null)
                return false;
        return true;
    }

    internal bool IsUnclaimedDefeatedDrone(EntityUid uid)
    {
        if (!TryComp<NpcDroneCleanupComponent>(uid, out var drone) || !drone.CoresInitialized || !drone.Defeated)
            return false;
        foreach (var core in drone.Cores)
            if (!TerminatingOrDeleted(core))
                return false;
        return IsUnclaimedCleanupGrid(uid);
    }

    private void LostDroneCore(EntityUid grid, EntityUid core, NpcDroneCleanupComponent drone)
    {
        // Shutdown and reparenting can both report a single loss. Never
        // restart the clock or infer defeat from an unregistered component.
        if (!drone.Cores.Remove(core) || !drone.CoresInitialized || drone.Defeated)
            return;
        foreach (var other in drone.Cores)
            if (!TerminatingOrDeleted(other))
                return;
        drone.Defeated = true;
        if (IsUnclaimedCleanupGrid(grid))
            Mark(grid, AgeCleanupKind.DefeatedDrone, DebrisLifetime);
    }

    internal void OnDroneGridSplit(Entity<NpcDroneCleanupComponent> source, ref PostGridSplitEvent args)
    {
        // At this point all anchored and loose entities of this fragment have
        // moved. Only a known NPC hull can confer provenance on a fresh grid.
        if (args.OldGrid != source.Owner || !source.Comp.CoresInitialized ||
            !source.Comp.Defeated && source.Comp.Cores.Count == 0 ||
            !IsUnclaimedCleanupGrid(source.Owner) || !IsUnclaimedCleanupGrid(args.Grid) ||
            HasComp<NpcDroneCleanupComponent>(args.Grid))
            return;

        var fragment = EnsureComp<NpcDroneCleanupComponent>(args.Grid);
        // Startup rebuilds the core list from the new grid. In particular a
        // fragment carrying a live core must not inherit the wreck's timer.
        if (fragment.CoresInitialized && fragment.Cores.Count == 0)
        {
            fragment.Defeated = true;
            Mark(args.Grid, AgeCleanupKind.DefeatedDrone, DebrisLifetime);
        }
    }
}
