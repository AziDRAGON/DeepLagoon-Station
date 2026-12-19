using Content.Server.Cargo.Systems;
using Content.Server._DeepLagoon.Cleanup;
using Content.Server.Power.Components;
using Content.Shared._Mono.CCVar;
using Content.Shared.Power.Components;
using Content.Shared.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Robust.Shared.Configuration;
using Robust.Server.Physics;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;

namespace Content.Server._Mono.Cleanup;

/// <summary>
/// This system cleans up small grid fragments that have less than a specified number of tiles after a delay.
/// </summary>
public sealed partial class GridCleanupSystem : BaseCleanupSystem<MapGridComponent>
{
    [Dependency] private CleanupHelperSystem _cleanup = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private IConfigurationManager _cfg = default!;
    [Dependency] private PricingSystem _pricing = default!;
    [Dependency] private AgeCleanupSystem _ageCleanup = default!;

    private float _maxDistance;
    private float _maxValue;
    private int _aggressiveTiles;
    private TimeSpan _duration;

    private HashSet<Entity<ApcComponent>> _apcList = new();

    private EntityQuery<BatteryComponent> _batteryQuery;

    public override void Initialize()
    {
        base.Initialize();

        _batteryQuery = GetEntityQuery<BatteryComponent>();
        SubscribeLocalEvent<NpcDroneCleanupComponent, PostGridSplitEvent>(_ageCleanup.OnDroneGridSplit);

        Subs.CVar(_cfg, MonoCVars.GridCleanupDistance, val => _maxDistance = val, true);
        Subs.CVar(_cfg, MonoCVars.GridCleanupMaxValue, val => _maxValue = val, true);
        Subs.CVar(_cfg, MonoCVars.GridCleanupDuration, val => _duration = TimeSpan.FromSeconds(val), true);
        Subs.CVar(_cfg, MonoCVars.GridCleanupAggressiveTiles, val => _aggressiveTiles = val, true);
        InitializeAppraisal();
    }

    protected override bool ShouldEntityCleanup(EntityUid uid) => ShouldCleanupGrid(uid);

    internal bool ShouldCleanupGrid(EntityUid uid)
    {
        if (TryComp<NpcDroneCleanupComponent>(uid, out var drone) && drone.Defeated)
            return _ageCleanup.IsDue(uid);
        if (!TryPrepareCleanup(uid, out var state, out var scale))
            return false;
        if (!state.IgnorePrice && _pricing.AppraiseGrid(uid) > _maxValue)
        {
            state.CleanupAccumulator = TimeSpan.Zero;
            return false;
        }
        return AdvanceCleanupTimer(state, scale);
    }

    // Only automatic cleanup uses this rule. A committed sale and a persisted
    // region retire their old grids under separate ownership protocols.
    internal bool CanContinueGridCleanup(EntityUid uid, bool beforeFirstBranch)
    {
        // The queue may have waited for hours since appraisal. Recheck activity
        // before touching the first entity, without crediting another interval.
        // Later branches still check ownership, docking and towing, but must not
        // scan for APCs or recompute distance from a partially dismantled hull.
        if (!beforeFirstBranch)
            return _ageCleanup.IsUnclaimedCleanupGrid(uid);

        if (!HasComp<GridCleanupGridComponent>(uid) ||
            !TryPrepareCleanup(uid, out var state, out _, revalidatePending: true) ||
            state.CleanupAccumulator < _duration)
            return false;

        // A cancelled retirement can be reappraised with the same low price.
        // Never allow that or IgnorePrice to bypass a protected deposit.
        if (!_ageCleanup.HasProtectedGridContents(uid))
            return true;
        state.CleanupAccumulator = TimeSpan.Zero;
        return false;
    }

    private bool TryPrepareCleanup(EntityUid uid, out GridCleanupGridComponent state, out float scale,
        bool revalidatePending = false)
    {
        state = default!;
        scale = 0;
        if (!TryComp<MetaDataComponent>(uid, out var metadata) || metadata.EntityPaused ||
            metadata.EntityLifeStage >= EntityLifeStage.Terminating || EntityManager.IsQueuedForDeletion(uid) ||
            !revalidatePending && EntityManager.System<Content.Server._DeepLagoon.Performance.StagedMapDeletionSystem>().IsPending(uid))
            return false;
        if (!_ageCleanup.IsUnclaimedCleanupGrid(uid) || !TryComp<PhysicsComponent>(uid, out var body))
        {
            if (TryComp<GridCleanupGridComponent>(uid, out var previous))
                previous.CleanupAccumulator = TimeSpan.Zero;
            return false;
        }

        var xform = Transform(uid);

        state = EnsureComp<GridCleanupGridComponent>(uid);

        var tiles = body.FixturesMass / ShuttleSystem.TileDensityMultiplier;
        scale = MathF.Min(MathF.Max(1f, tiles) / Math.Max(1, _aggressiveTiles), 1f);

        if (!state.IgnoreIFF && TryComp<IFFComponent>(uid, out var iff) && (iff.Flags & IFFFlags.HideLabel) == 0 // delete only if IFF off
            || _cleanup.HasNearbyPlayers(xform.Coordinates, state.DistanceOverride ?? _maxDistance * scale * scale) // square it
            || !state.IgnorePowered && HasPoweredAPC((uid, xform))) // don't delete if it has powered APCs
        {
            state.CleanupAccumulator = TimeSpan.FromSeconds(0);
            return false;
        }
        return true;
    }

    private bool AdvanceCleanupTimer(GridCleanupGridComponent state, float scale)
    {
        if (state.CleanupAccumulator < _duration)
        {
            state.CleanupAccumulator += _cleanupInterval * state.CleanupAcceleration / scale;
            return false;
        }

        return true;
    }

    bool HasPoweredAPC(Entity<TransformComponent> grid)
    {
        _apcList.Clear();
        var worldAABB = _lookup.GetWorldAABB(grid, grid.Comp);

        _lookup.GetEntitiesIntersecting<ApcComponent>(grid.Comp.MapID, worldAABB, _apcList);

        foreach (var apc in _apcList)
        {
            // charge check should ideally be a comparision to 0f but i don't trust that
            if (_batteryQuery.TryComp(apc, out var battery)
                && battery.CurrentCharge > battery.MaxCharge * 0.01f
                && apc.Comp.MainBreakerEnabled // if it's disabled consider it depowered
            )
                return true;
        }
        return false;
    }
}
