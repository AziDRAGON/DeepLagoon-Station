using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Content.Shared.Projectiles;
using Content.Shared.Shuttles.Components;
using Content.Shared.Shuttles.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Player;
using Content.Server.Popups;
using Robust.Shared.Network;

namespace Content.Server._DeepLagoon.SpaceChunks;

public sealed partial class SpaceChunkSystem
{
    [Dependency] private ISharedPlayerManager _players = default!;
    [Dependency] private SharedPhysicsSystem _physics = default!;
    [Dependency] private PopupSystem _popups = default!;
    private readonly List<(EntityUid Map, Box2 Bounds)> _demand = new();
    private readonly HashSet<EntityUid> _eyes = new();
    private readonly Dictionary<EntityUid, float> _radarRanges = new();
    // Exactly one node per requested region. While reading it is detached, so
    // repeated radar/FTL requests cannot queue a second copy of the same load.
    private readonly Dictionary<Guid, LinkedListNode<Guid>> _requested = new();
    private readonly LinkedList<Guid> _requestQueue = new();
    private readonly LinkedList<Guid> _urgentRequestQueue = new();
    private bool _waitingForRetirement;
    private readonly Dictionary<EntityUid, (EntityUid Map, Box2 Bounds)> _held = new();
    private readonly HashSet<Guid> _candidates = new();
    private readonly List<KeyValuePair<EntityUid, PhysicsComponent?>> _movingFrame = new();
    private readonly List<EntityUid> _heldFrame = new();
    private EntityQuery<PhysicsComponent> _travelBodies;
    private EntityQuery<TransformComponent> _travelTransforms;

    // One bit per Y cell in a 64-cell column. A completed cell cannot add another
    // request during this pass. A partially intersected bucket must be revisited.
    private struct DemandStrip
    {
        public ulong Complete;
        public ulong Partial;
    }

    private readonly Dictionary<(EntityUid Map, int X, int StripY), DemandStrip> _demandStrips = new();
    private readonly Dictionary<(EntityUid Map, Vector2i Cell), HashSet<Guid>> _partialDemandCells = new();
    private readonly Dictionary<EntityUid, Box2> _directDemandCoverage = new();

    private void CollectDemand()
    {
        _demand.Clear(); _eyes.Clear(); _radarRanges.Clear();
        var radars = EntityQueryEnumerator<RadarConsoleComponent, TransformComponent>();
        while (radars.MoveNext(out _, out var radar, out var transform))
            if (transform.GridUid is { } grid)
                _radarRanges[grid] = Math.Max(_radarRanges.GetValueOrDefault(grid), radar.MaxRange);
        foreach (var session in _players.Sessions)
        {
            if (session.AttachedEntity is { } actor) DemandEntity(actor);
            foreach (var eye in session.ViewSubscriptions) DemandEntity(eye);
        }
        var jumps = AllEntityQuery<FTLComponent>();
        while (jumps.MoveNext(out var jump))
            if (Exists(jump.TargetCoordinates.EntityId) && _transform.GetMap(jump.TargetCoordinates) is { } map && World(map))
                _demand.Add((map, Box2.CenteredAround(_transform.ToMapCoordinates(jump.TargetCoordinates).Position,
                    new Vector2(Math.Max(256, _cfg.GetCVar(SpaceChunkCVars.WarmRange)) * 2))));
        var shots = EntityQueryEnumerator<ProjectileComponent, TransformComponent>();
        while (shots.MoveNext(out var uid, out _, out _)) DemandEntity(uid);
        foreach (var (uid, cached) in _moving)
            if (!RestingCargo(cached) && _travelBodies.TryComp(uid, out var body) &&
                body.LinearVelocity.LengthSquared() > .0001f && !TerminatingOrDeleted(uid))
                DemandEntity(uid);
    }

    // Test the live component at the point of use. Wake can precede velocity
    // assignment, and SetLinearVelocity(..., wakeBody: false) can bypass wake.
    // A replacement or removal during a pause callback invalidates the shortcut.
    private static bool RestingCargo(PhysicsComponent? body) =>
        body is { Deleted: false, Awake: false } && body.LinearVelocity.LengthSquared() <= .0001f;

    private void DemandEntity(EntityUid uid)
    {
        if (!_eyes.Add(uid) || TerminatingOrDeleted(uid) || !TryComp<TransformComponent>(uid, out var xform) ||
            xform.MapUid is not { } map || !World(map)) return;
        var position = _transform.GetWorldPosition(uid);
        if (TryComp<EyeComponent>(uid, out var eye)) position += eye.Offset;
        var radius = Math.Max(256, _cfg.GetCVar(SpaceChunkCVars.WarmRange));
        if (xform.GridUid is { } grid)
        {
            radius = Math.Max(radius, _radarRanges.GetValueOrDefault(grid, SharedRadarConsoleSystem.DefaultMaxRange));
            if (TryComp<MapGridComponent>(grid, out var hull)) radius += hull.LocalAABB.Size.Length() * .5f;
        }
        var area = Box2.CenteredAround(position, new Vector2(radius * 2));
        var ahead = area.Translated(_physics.GetMapLinearVelocity(uid) * Lookahead);
        _demand.Add((map, Box2.Union(area, ahead)));
    }

    private bool Demanded(EntityUid map, Box2 bounds)
    {
        foreach (var demand in _demand)
            if (demand.Map == map && demand.Bounds.Intersects(bounds)) return true;
        return false;
    }
    private static IEnumerable<Vector2i> Cells(Box2 box)
    {
        var min = Content.Server.Worldgen.WorldGen.WorldToChunkCoords(box.BottomLeft).Floored();
        var max = Content.Server.Worldgen.WorldGen.WorldToChunkCoords(box.TopRight).Floored();
        for (var x = min.X; x <= max.X; x++) for (var y = min.Y; y <= max.Y; y++) yield return new(x, y);
    }

    private bool ScanRegionsDirectly(Box2 area, out Vector2i min, out Vector2i max)
    {
        min = Content.Server.Worldgen.WorldGen.WorldToChunkCoords(area.BottomLeft).Floored();
        max = Content.Server.Worldgen.WorldGen.WorldToChunkCoords(area.TopRight).Floored();
        return ((long)max.X - min.X + 1) * ((long)max.Y - min.Y + 1) > _cold.Count;
    }

    private void FindCold(EntityUid map, Box2 area)
    {
        _candidates.Clear();
        if (ScanRegionsDirectly(area, out var min, out var max))
        {
            foreach (var (id, region) in _cold) if (region.Map == map && region.Bounds.Intersects(area)) _candidates.Add(id);
            return;
        }
        // ProtectTravel calls this for each moving root. Reuse the bounds and
        // preserve the X-then-Y request order without allocating a Cells iterator.
        for (var x = min.X; x <= max.X; x++)
        for (var y = min.Y; y <= max.Y; y++)
            if (_coldCells.TryGetValue((map, new Vector2i(x, y)), out var regions))
                foreach (var id in regions)
                    if (_cold.TryGetValue(id, out var region) && region.Bounds.Intersects(area)) _candidates.Add(id);
    }

    private void RequestDemandedRegions()
    {
        if (_cold.Count == 0)
            return;

        try
        {
            foreach (var (map, area) in _demand)
                RequestArea(map, area);
        }
        finally
        {
            _demandStrips.Clear();
            _partialDemandCells.Clear();
            _directDemandCoverage.Clear();
        }
    }

    private void RequestArea(EntityUid map, Box2 area)
    {
        if (ScanRegionsDirectly(area, out var min, out var max))
        {
            RequestDirectArea(map, area);
            return;
        }

        // Preserve the X-then-Y traversal and the order within each bucket.
        var firstStrip = min.Y >> 6;
        var lastStrip = max.Y >> 6;
        for (var x = min.X; x <= max.X; x++)
        {
            for (var stripY = firstStrip; stripY <= lastStrip; stripY++)
            {
                var first = stripY == firstStrip ? min.Y & 63 : 0;
                var last = stripY == lastStrip ? max.Y & 63 : 63;
                var mask = (ulong.MaxValue << first) & (ulong.MaxValue >> (63 - last));
                RequestDemandStrip(map, area, x, stripY, mask);
            }
        }
    }

    private void RequestDirectArea(EntityUid map, Box2 area)
    {
        ref var covered = ref CollectionsMarshal.GetValueRefOrAddDefault(_directDemandCoverage, map, out var hasCoverage);
        if (hasCoverage && covered.Contains(area))
            return;

        foreach (var (id, region) in _cold)
        {
            if (region.Map == map && region.Bounds.Intersects(area) &&
                (!hasCoverage || !region.Bounds.Intersects(covered)))
                RequestRegion(id);
        }

        // A bounding box can stand for both areas only if they fill the whole box.
        // Requests are retained for the whole demand pass, so a covered region is already queued.
        var aligned = (covered.Left == area.Left && covered.Right == area.Right) ||
                      (covered.Bottom == area.Bottom && covered.Top == area.Top);
        covered = hasCoverage && aligned && covered.Intersects(area) ? Box2.Union(covered, area) : area;
    }

    private void RequestDemandStrip(EntityUid map, Box2 area, int x, int stripY, ulong mask)
    {
        ref var strip = ref CollectionsMarshal.GetValueRefOrAddDefault(_demandStrips, (map, x, stripY), out _);
        var pending = mask & ~strip.Complete;
        while (pending != 0)
        {
            var offset = BitOperations.TrailingZeroCount(pending);
            var bit = 1UL << offset;
            pending &= pending - 1;
            var cell = (map, new Vector2i(x, (stripY << 6) + offset));
            var partial = (strip.Partial & bit) != 0;
            var bucket = partial ? _partialDemandCells[cell] : _coldCells.GetValueOrDefault(cell);
            if (bucket == null || RequestCell(bucket, area))
                strip.Complete |= bit;
            else if (!partial)
            {
                _partialDemandCells.Add(cell, bucket);
                strip.Partial |= bit;
            }
        }
    }

    private bool RequestCell(HashSet<Guid> bucket, Box2 area)
    {
        var complete = true;
        foreach (var id in bucket)
        {
            if (!_cold.TryGetValue(id, out var region))
                continue;
            if (region.Bounds.Intersects(area))
                RequestRegion(id);
            else if (!_requested.ContainsKey(id))
                complete = false;
        }
        return complete;
    }

    private void RequestRegion(Guid id, bool urgent = false)
    {
        if (!_requested.TryGetValue(id, out var node))
        {
            _requested.Add(id, (urgent ? _urgentRequestQueue : _requestQueue).AddLast(id));
            return;
        }
        if (!urgent || node.List == _urgentRequestQueue) return;
        if (node.List == null)
        {
            if (_load is { } load && load.Region.Id == id) load.Urgent = true;
            return;
        }
        _requestQueue.Remove(node);
        _urgentRequestQueue.AddLast(node);
    }
    private void RequestAll() { foreach (var id in _cold.Keys) RequestRegion(id); }

    /// <summary>Used by FTL before leaving hyperspace. A failed disk read never permits arrival into an absent hull.</summary>
    public bool PrepareArrival(EntityCoordinates coordinates, float radius = 256)
    {
        if (_staging.Count > 0 && IsStagingMap(_transform.GetMap(coordinates))) return false;
        if (_cold.Count == 0 && _work == null && _load == null) return true;
        if (!Exists(coordinates.EntityId) || _transform.GetMap(coordinates) is not { } map || !World(map)) return true;
        return AreaReady(map, Box2.CenteredAround(_transform.ToMapCoordinates(coordinates).Position, new Vector2(radius * 2)),
            allowUnloadedMaterials: true);
    }
    private bool AreaReady(EntityUid map, Box2 area, bool allowUnloadedMaterials)
    {
        FindCold(map, area);
        var blocking = false;
        foreach (var id in _candidates)
        {
            var affectsTravel = !allowUnloadedMaterials || !_cold[id].LooseMaterialsOnly;
            RequestRegion(id, urgent: affectsTravel);
            blocking |= affectsTravel;
        }
        return !blocking && (_work == null || (allowUnloadedMaterials && _work.LooseMaterialsOnly) ||
            _work.Map != map || !_work.Bounds.Intersects(area));
    }
    private void ProtectTravel(float frameTime)
    {
        if (_cold.Count == 0 && _work == null && _held.Count == 0) return;
        // The large predictive halo normally completes reads long before entry.
        // At the last boundary, wait instead of tunnelling through an unloaded hull.
        _movingFrame.Clear(); _movingFrame.AddRange(_moving);
        foreach (var (uid, cached) in _movingFrame)
        {
            if (cached is { Deleted: true } && _moving.TryGetValue(uid, out var current) && ReferenceEquals(current, cached))
                _moving[uid] = null;
            if (RestingCargo(cached) || !_travelBodies.TryComp(uid, out var body) || body.LinearVelocity.LengthSquared() <= .0001f ||
                _held.ContainsKey(uid) || TerminatingOrDeleted(uid) || !_travelTransforms.TryComp(uid, out var xform)) continue;
            if (xform.MapUid is not { } map || !World(map) || _retiring.Contains(uid)) continue;
            var area = Bounds(uid).Enlarged(32);
            area = Box2.Union(area, area.Translated(_physics.GetMapLinearVelocity(uid) * Math.Max(frameTime * 2, .5f)));
            if (AreaReady(map, area, allowUnloadedMaterials: HasComp<MapGridComponent>(uid))) continue;
            if (!MetaData(uid).EntityPaused)
            {
                _held[uid] = (map, area); _meta.SetEntityPaused(uid, true);
                if (HasComp<Content.Server.Shuttles.Components.ShuttleComponent>(uid) || HasComp<ActorComponent>(uid))
                    _popups.PopupEntity("Загружается область космоса…", uid, Filter.Pvs(uid), true);
            }
        }
        _movingFrame.Clear();
        _heldFrame.Clear();
        _heldFrame.AddRange(_held.Keys);
        foreach (var uid in _heldFrame)
        {
            if (!_held.TryGetValue(uid, out var blocked)) continue;
            if (TerminatingOrDeleted(uid)) { _held.Remove(uid); continue; }
            var xform = Transform(uid);
            if (xform.MapUid == blocked.Map &&
                !AreaReady(blocked.Map, blocked.Bounds, allowUnloadedMaterials: HasComp<MapGridComponent>(uid))) continue;
            _held.Remove(uid);
            ReleaseChunkPause(uid);
        }
    }
}
