using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Content.Shared.NPC;
using Content.Shared.Parallax.Biomes;
using Content.Shared.Physics;
using Robust.Shared.Collections;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Events;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Content.Server.NPC.Pathfinding;

public sealed partial class PathfindingSystem
{
    private static readonly TimeSpan UpdateCooldown = TimeSpan.FromSeconds(0.45);
    private const int NavChunksPerTick = 8;
    private const int NavChunksPerGrid = 4;
    // The same index identifies a chunk through both passes. A grid's whole batch is
    // finished before the next grid reuses these buffers. No live PathPoly is pooled.
    private readonly NavBuffer[] _navBuffers =
        Enumerable.Range(0, NavChunksPerGrid).Select(_ => new NavBuffer()).ToArray();

    private sealed class NavBuffer
    {
        public readonly PathfindingBreadcrumb[,] Points =
            new PathfindingBreadcrumb[GridPathfindingChunk.Extent, GridPathfindingChunk.Extent];
        public readonly List<(Box2 Box, PathfindingData Data)>[] Polygons =
            new List<(Box2 Box, PathfindingData Data)>[ChunkSize * ChunkSize];

        public NavBuffer()
        {
            for (var i = 0; i < Polygons.Length; i++)
                Polygons[i] = new();
        }
    }

    private static readonly TimeSpan NavTimePerTick = TimeSpan.FromMilliseconds(2);
    private readonly Queue<EntityUid> _dirtyNavGrids = new();
    private readonly HashSet<EntityUid> _queuedNavGrids = new();
    private int _pendingNavChunks;
    private TimeSpan _nextSlowNavReport;

    // What relevant collision groups we track for pathfinding.
    // Stuff like chairs have collision but aren't relevant for mobs.
    public const int PathfindingCollisionMask = (int) CollisionGroup.MobMask;
    public const int PathfindingCollisionLayer = (int) CollisionGroup.MobLayer;

    /// <summary>
    ///     If true, UpdateGrid() will not process grids.
    /// </summary>
    /// <remarks>
    ///     Useful if something like a large explosion is in the process of shredding the grid, as it avoids unneccesary
    ///     updating.
    /// </remarks>
    public bool PauseUpdating = false;

    private readonly Stopwatch _stopwatch = new();

    // Probably can't pool polys as there might be old pathfinding refs to them.

    private void InitializeGrid()
    {
        SubscribeLocalEvent<GridInitializeEvent>(OnGridInit);
        SubscribeLocalEvent<GridRemovalEvent>(OnGridRemoved);
        SubscribeLocalEvent<GridPathfindingComponent, ComponentShutdown>(OnGridPathShutdown);
        SubscribeLocalEvent<CollisionChangeEvent>(OnCollisionChange);
        SubscribeLocalEvent<CollisionLayerChangeEvent>(OnCollisionLayerChange);
        SubscribeLocalEvent<PhysicsBodyTypeChangedEvent>(OnBodyTypeChange);
        SubscribeLocalEvent<TileChangedEvent>(OnTileChange);
        _transform.OnGlobalMoveEvent += OnMoveEvent;
    }

    private void OnTileChange(ref TileChangedEvent ev)
    {
        foreach (var change in ev.Changes)
        {
            if (change.OldTile.IsEmpty == change.NewTile.IsEmpty)
                continue;

            DirtyChunk(ev.Entity, _maps.GridTileToLocal(ev.Entity, ev.Entity.Comp, change.GridIndices));
        }
    }


    private void OnGridPathShutdown(
        EntityUid uid,
        GridPathfindingComponent component,
        ComponentShutdown args)
    {
        foreach (var portal in component.PortalLookup.Keys.ToArray())
        {
            RemovePortal(portal.Handle);
        }

        foreach (var chunk in component.Chunks)
        {
            foreach (var poly in chunk.Value.Polygons)
            {
                ClearTilePolys(poly);
            }
        }

        component.PortalLookup.Clear();
        component.DirtyPortals.Clear();

        ClearDirtyNavChunks(component);
        component.Chunks.Clear();
    }

    private void UpdateGrid(ParallelOptions options)
    {
        if (PauseUpdating)
            return;

        var curTime = _timing.CurTime;
#if DEBUG
        var updateCount = 0;
#endif
        _stopwatch.Restart();
        var chunksRemaining = NavChunksPerTick;

        EntityManager.DiagnosticWorkTiming?.Invoke(
    "npc.pathfinding.pending_chunks", 0, _pendingNavChunks);

        // Keep the waiting order across ticks. Rebuilding an index into a filtered
        // list can starve a persistent grid whenever earlier grids become clean
        // and dirty again. New or returning grids join the tail instead.
        var waiting = _dirtyNavGrids.Count;
        for (var visited = 0; visited < waiting; visited++)
        {
            if (chunksRemaining == 0 ||
                chunksRemaining < NavChunksPerTick && _stopwatch.Elapsed >= NavTimePerTick)
                break;
            var uid = _dirtyNavGrids.Dequeue();
            _queuedNavGrids.Remove(uid);
            if (TerminatingOrDeleted(uid) || !TryComp<GridPathfindingComponent>(uid, out var comp)
                || comp.DirtyChunks.Count == 0 || !_gridQuery.TryGetComponent(uid, out var mapGridComp))
                continue;
            var pathfinding = new Entity<GridPathfindingComponent>(uid, comp);
            // TODO: Dump all this shit and just do it live it's probably fast enough.
            if (curTime < comp.NextUpdate)
            {
                QueueDirtyGrid(uid);
                continue;
            }

            var diagnostic = EntityManager.DiagnosticWorkTiming;
            var selectedAt = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            var dirtyPortals = comp.DirtyPortals;
            dirtyPortals.Clear();

            var biome = TryComp<BiomeComponent>(uid, out var terrain) && terrain.Enabled;
            var count = Math.Min(comp.DirtyChunks.Count, Math.Min(NavChunksPerGrid, chunksRemaining));
            chunksRemaining -= count;

            var origins = comp.DirtyChunks.Take(count).ToArray();
            var dirt = new List<GridPathfindingChunk>(count);
            foreach (var origin in origins)
            {
                if (!biome || mapGridComp.TileSize != 1 || !DropEmptyBiomeNavChunk(uid, mapGridComp, comp, origin))
                    dirt.Add(GetChunk(origin, uid, pathfinding));
            }

            foreach (var origin in origins)
            {
                if (comp.DirtyChunks.Remove(origin))
                    _pendingNavChunks--;
            }
            if (comp.DirtyChunks.Count > 0)
                QueueDirtyGrid(uid);
            if (dirt.Count == 0)
            {
                diagnostic?.Invoke("npc.pathfinding.prune_chunks", System.Diagnostics.Stopwatch.GetTimestamp() - selectedAt, count);
                continue;
            }

            EntityManager.DiagnosticWorkTiming?.Invoke("npc.pathfinding.mesh_chunks", 0, dirt.Count);

            // We force clear portals in a single-threaded context to be safe
            // as they may not be thread-safe to touch.
            foreach (var chunk in dirt)
            {
                foreach (var (_, poly) in chunk.PortalPolys)
                {
                    ClearPoly(poly);
                }

                chunk.PortalPolys.Clear();

                foreach (var portal in chunk.Portals)
                {
                    dirtyPortals.Add(portal);
                }
            }

            // TODO: Inflate grid bounds slightly and get chunks.
            // This is for map <> grid pathfinding

            // These bounded batches are too small to justify waiting for workers
            // that may all be busy serializing player states.
            var breadcrumbsAt = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            ForNavChunks(dirt.Count, options, i =>
            {
                BuildBreadcrumbs(dirt[i], (uid, mapGridComp), i);
            });

            const int Division = 4;
            var clearingAt = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

            // You can safely do this in parallel as long as no neighbor chunks are being touched in the same iteration.
            // You essentially do bottom left, bottom right, top left, top right in quadrants.
            // For each 4x4 block of chunks.

            // i.e. first iteration: 0,0; 2,0; 0,2
            // second iteration: 1,0; 3,0; 1;2
            // third iteration: 0,1; 2,1; 0,3 etc

            for (var it = 0; it < Division; it++)
            {
                var it1 = it;

                ForNavChunks(dirt.Count, options, j =>
                {
                    var chunk = dirt[j];
                    // Check if the chunk is safe on this iteration.
                    var x = Math.Abs(chunk.Origin.X % 2);
                    var y = Math.Abs(chunk.Origin.Y % 2);
                    var index = x * 2 + y;

                    if (index != it1)
                        return;

                    ClearOldPolys(chunk, uid, j);
                });
            }

            // TODO: You can probably skimp on some neighbor chunk caches
            var meshingAt = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            for (var it = 0; it < Division; it++)
            {
                var it1 = it;

                ForNavChunks(dirt.Count, options, j =>
                {
                    var chunk = dirt[j];
                    // Check if the chunk is safe on this iteration.
                    var x = Math.Abs(chunk.Origin.X % 2);
                    var y = Math.Abs(chunk.Origin.Y % 2);
                    var index = x * 2 + y;

                    if (index != it1)
                        return;

                    BuildNavmesh(chunk, pathfinding);
#if DEBUG
                    Interlocked.Increment(ref updateCount);
#endif
                });
            }

            // Handle portals at the end after having cleared their neighbors above.
            // We do this because there's no guarantee of where these are for chunks.
            var portalsAt = diagnostic != null ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            foreach (var portal in dirtyPortals)
            {
                var polyA = GetPoly(portal.CoordinatesA);
                var polyB = GetPoly(portal.CoordinatesB);

                if (polyA == null || polyB == null)
                    continue;

                DebugTools.Assert((polyA.Data.Flags & PathfindingBreadcrumbFlag.Invalid) == 0x0);
                DebugTools.Assert((polyB.Data.Flags & PathfindingBreadcrumbFlag.Invalid) == 0x0);
                var chunkA = GetChunk(polyA.ChunkOrigin, polyA.GraphUid);
                var chunkB = GetChunk(polyB.ChunkOrigin, polyB.GraphUid);

                chunkA.PortalPolys.TryAdd(portal, polyA);
                chunkB.PortalPolys.TryAdd(portal, polyB);
                AddNeighbors(polyA, polyB);
            }

            if (diagnostic != null)
            {
                var finishedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                diagnostic("npc.pathfinding.select_chunks", breadcrumbsAt - selectedAt, dirt.Count);
                diagnostic("npc.pathfinding.breadcrumbs", clearingAt - breadcrumbsAt, dirt.Count);
                diagnostic("npc.pathfinding.clear_polys", meshingAt - clearingAt, dirt.Count);
                diagnostic("npc.pathfinding.build_mesh", portalsAt - meshingAt, dirt.Count);
                diagnostic("npc.pathfinding.portals", finishedAt - portalsAt, dirtyPortals.Count);
                if (System.Diagnostics.Stopwatch.GetElapsedTime(selectedAt, finishedAt) >= _timing.TickPeriod
                    && _timing.RealTime >= _nextSlowNavReport)
                {
                    _nextSlowNavReport = _timing.RealTime + TimeSpan.FromSeconds(10);
                    Log.Warning($"Slow NPC navigation rebuild: grid={uid} chunks={dirt.Count} pending={comp.DirtyChunks.Count} " +
                        $"select_ms={System.Diagnostics.Stopwatch.GetElapsedTime(selectedAt, breadcrumbsAt).TotalMilliseconds:F2} " +
                        $"breadcrumbs_ms={System.Diagnostics.Stopwatch.GetElapsedTime(breadcrumbsAt, clearingAt).TotalMilliseconds:F2} " +
                        $"clear_ms={System.Diagnostics.Stopwatch.GetElapsedTime(clearingAt, meshingAt).TotalMilliseconds:F2} " +
                        $"mesh_ms={System.Diagnostics.Stopwatch.GetElapsedTime(meshingAt, portalsAt).TotalMilliseconds:F2} " +
                        $"portals_ms={System.Diagnostics.Stopwatch.GetElapsedTime(portalsAt, finishedAt).TotalMilliseconds:F2}");
                }
            }

        }
    }

    private static void ForNavChunks(int count, ParallelOptions options, Action<int> work)
    {
        if (count > NavChunksPerGrid)
        {
            Parallel.For(0, count, options, work);
            return;
        }

        for (var i = 0; i < count; i++)
            work(i);
    }

    private void QueueDirtyGrid(EntityUid uid)
    {
        if (_queuedNavGrids.Add(uid))
            _dirtyNavGrids.Enqueue(uid);
    }

    public void MarkDirtyNavChunk(
        EntityUid uid,
        GridPathfindingComponent component,
        Vector2i origin)
    {
        if (component.DirtyChunks.Add(origin))
            _pendingNavChunks++;

        QueueDirtyGrid(uid);
    }

    public void ClearDirtyNavChunks(
        GridPathfindingComponent component)
    {
        _pendingNavChunks -= component.DirtyChunks.Count;
        component.DirtyChunks.Clear();
    }

    private bool DropEmptyBiomeNavChunk(EntityUid uid, MapGridComponent grid, GridPathfindingComponent pathfinding,
        Vector2i origin)
    {
        if (pathfinding.Chunks.TryGetValue(origin, out var chunk) &&
            (chunk.Portals.Count != 0 || chunk.PortalPolys.Count != 0))
            return false;

        var start = origin * ChunkSize;
        for (var x = 0; x < ChunkSize; x++)
        {
            for (var y = 0; y < ChunkSize; y++)
            {
                if (!_maps.GetTileRef(uid, grid, start + new Vector2i(x, y)).Tile.IsEmpty)
                    return false;
            }
        }

        if (chunk != null)
        {
            foreach (var polys in chunk.Polygons)
                ClearTilePolys(polys);

            pathfinding.Chunks.Remove(origin);
        }

        return true;
    }

    private bool IsBodyRelevant(FixturesComponent fixtures)
    {
        foreach (var fixture in fixtures.Fixtures.Values)
        {
            if (!fixture.Hard)
                continue;

            if ((fixture.CollisionMask & PathfindingCollisionLayer) != 0x0 ||
                (fixture.CollisionLayer & PathfindingCollisionMask) != 0x0)
            {
                return true;
            }
        }

        return false;
    }

    private void OnCollisionChange(ref CollisionChangeEvent ev)
    {
        var xform = Transform(ev.BodyUid);

        if (xform.GridUid == null)
            return;

        // This will also rebuild on door open / closes which I think is good?
        var aabb = _lookup.GetAABBNoContainer(ev.BodyUid, xform.Coordinates.Position, xform.LocalRotation);
        DirtyChunkArea(xform.GridUid.Value, aabb);
    }

    private void OnCollisionLayerChange(ref CollisionLayerChangeEvent ev)
    {
        var xform = Transform(ev.Body);

        if (xform.GridUid == null)
            return;

        var aabb = _lookup.GetAABBNoContainer(ev.Body, xform.Coordinates.Position, xform.LocalRotation);
        DirtyChunkArea(xform.GridUid.Value, aabb);
    }

    private void OnBodyTypeChange(ref PhysicsBodyTypeChangedEvent ev)
    {
        if (TryComp(ev.Entity, out TransformComponent? xform) &&
            xform.GridUid != null)
        {
            var aabb = _lookup.GetAABBNoContainer(ev.Entity, xform.Coordinates.Position, xform.LocalRotation);
            DirtyChunkArea(xform.GridUid.Value, aabb);
        }
    }

    private void OnMoveEvent(ref MoveEvent ev)
    {
        if (!_fixturesQuery.TryGetComponent(ev.Sender, out var fixtures) ||
            !IsBodyRelevant(fixtures) ||
            _gridQuery.HasComponent(ev.Sender))
        {
            return;
        }

        var gridUid = ev.Component.GridUid;
        var oldGridUid = ev.OldPosition.EntityId == ev.NewPosition.EntityId
            ? gridUid
            : _transform.GetGrid((ev.Entity.Owner, ev.Component));

        if (oldGridUid != null && oldGridUid != gridUid)
        {
            var aabb = _lookup.GetAABBNoContainer(ev.Sender, ev.OldPosition.Position, ev.OldRotation);
            DirtyChunkArea(oldGridUid.Value, aabb);
        }

        if (gridUid != null)
        {
            var aabb = _lookup.GetAABBNoContainer(ev.Sender, ev.NewPosition.Position, ev.NewRotation);
            DirtyChunkArea(gridUid.Value, aabb);
        }
    }

    private void OnGridInit(GridInitializeEvent ev)
    {
        EnsureComp<GridPathfindingComponent>(ev.EntityUid);

        // Pathfinder refactor
        var mapGrid = Comp<MapGridComponent>(ev.EntityUid);

        for (var x = Math.Floor(mapGrid.LocalAABB.Left); x <= Math.Ceiling(mapGrid.LocalAABB.Right + ChunkSize); x += ChunkSize)
        {
            for (var y = Math.Floor(mapGrid.LocalAABB.Bottom); y <= Math.Ceiling(mapGrid.LocalAABB.Top + ChunkSize); y += ChunkSize)
            {
                DirtyChunk(ev.EntityUid, _maps.GridTileToLocal(ev.EntityUid, mapGrid, new Vector2i((int)x, (int)y)));
            }
        }
    }

    private void OnGridRemoved(GridRemovalEvent ev)
    {
        RemComp<GridPathfindingComponent>(ev.EntityUid);
    }

    /// <summary>
    /// Queues the entire relevant chunk to be re-built in the next update.
    /// </summary>
    private void DirtyChunk(EntityUid gridUid, EntityCoordinates coordinates)
    {
        if (!TryComp<GridPathfindingComponent>(gridUid, out var comp))
            return;

        var currentTime = _timing.CurTime;

        if (comp.DirtyChunks.Count == 0 && comp.NextUpdate < currentTime && !MetaData(gridUid).EntityPaused)
            comp.NextUpdate = currentTime + UpdateCooldown;

        MarkDirtyNavChunk(
            gridUid,
            comp,
            GetOrigin(coordinates, gridUid));
    }

    private void DirtyChunkArea(EntityUid gridUid, Box2 aabb)
    {
        if (!TryComp<GridPathfindingComponent>(gridUid, out var comp))
            return;

        var currentTime = _timing.CurTime;

        if (comp.DirtyChunks.Count == 0 && comp.NextUpdate < currentTime && !MetaData(gridUid).EntityPaused)
            comp.NextUpdate = currentTime + UpdateCooldown;

        // This assumes you never have bounds equal to or larger than 2 * ChunkSize.
        ReadOnlySpan<Vector2> corners = stackalloc Vector2[]
        {
    aabb.BottomLeft,
    aabb.TopRight,
    aabb.BottomRight,
    aabb.TopLeft
        };
        foreach (var corner in corners)
        {
            var sampledPoint = new Vector2i(
                (int) Math.Floor((corner.X) / ChunkSize),
                (int) Math.Floor((corner.Y) / ChunkSize));

            MarkDirtyNavChunk(gridUid, comp, sampledPoint);
        }
    }

    private GridPathfindingChunk GetChunk(Vector2i origin, EntityUid uid, GridPathfindingComponent? component = null)
    {
        if (!Resolve(uid, ref component))
        {
            throw new InvalidOperationException();
        }

        if (component.Chunks.TryGetValue(origin, out var chunk))
            return chunk;

        chunk = new GridPathfindingChunk()
        {
            Origin = origin,
        };

        component.Chunks[origin] = chunk;
        return chunk;
    }

    private bool TryGetChunk(Vector2i origin, GridPathfindingComponent component, [NotNullWhen(true)] out GridPathfindingChunk? chunk)
    {
        return component.Chunks.TryGetValue(origin, out chunk);
    }

    private byte GetIndex(int x, int y)
    {
        return (byte) (x * ChunkSize + y);
    }

    private Vector2i GetOrigin(Vector2 localPos)
    {
        return new Vector2i((int) Math.Floor(localPos.X / ChunkSize), (int) Math.Floor(localPos.Y / ChunkSize));
    }

    private Vector2i GetOrigin(EntityCoordinates coordinates, EntityUid gridUid)
    {
        var localPos = Vector2.Transform(_transform.ToMapCoordinates(coordinates).Position, _transform.GetInvWorldMatrix(gridUid));
        return new Vector2i((int) Math.Floor(localPos.X / ChunkSize), (int) Math.Floor(localPos.Y / ChunkSize));
    }

    private void BuildBreadcrumbs(GridPathfindingChunk chunk, Entity<MapGridComponent> grid, int slot)
    {
        // var sw = new Stopwatch(); // Mono - these are unused
        // sw.Start();
        var points = _navBuffers[slot].Points;
        var gridOrigin = chunk.Origin * ChunkSize;
        var tileEntities = new ValueList<EntityUid>();
        var chunkPolys = _navBuffers[slot].Polygons;

        // A conservative prepass identifies tiles that can contain obstacles.
        // Keep the exact lookup (and its ordering) on those tiles: overlapping
        // fixtures can affect door flags and damage as well as collision bits.
        // On unit tiles every sampled point lies inside this chunk's bounds.
        // Other grid scales retain the original per-tile query entirely.
        var size = grid.Comp.TileSize;
        Span<bool> occupied = stackalloc bool[ChunkSize * ChunkSize];
        occupied.Clear();
        var candidates = new HashSet<EntityUid>();
        if (size == 1)
        {
            var bounds = new Box2((Vector2)gridOrigin, (Vector2)(gridOrigin + new Vector2i(ChunkSize, ChunkSize)));
            _lookup.GetLocalEntitiesIntersecting(grid.Owner, bounds, candidates,
                LookupFlags.Dynamic | LookupFlags.Static | LookupFlags.Approximate);
            foreach (var ent in candidates)
            {
                if (!_fixturesQuery.TryGetComponent(ent, out var fixtures) || !IsBodyRelevant(fixtures))
                    continue;
                var xform = _xformQuery.GetComponent(ent);
                if (xform.ParentUid != grid.Owner)
                    continue;
                var tilePos = _maps.LocalToTile(grid.Owner, grid.Comp, xform.Coordinates) - gridOrigin;
                if (tilePos.X < 0 || tilePos.X >= ChunkSize || tilePos.Y < 0 || tilePos.Y >= ChunkSize)
                    continue;
                occupied[tilePos.X * ChunkSize + tilePos.Y] = true;
            }
        }
        var available = new HashSet<EntityUid>();

        for (var i = 0; i < chunkPolys.Length; i++)
        {
            chunkPolys[i].Clear();
        }

        var tilePolys = new ValueList<Box2i>(SubStep);

        // Need to get the relevant polygons in each tile.
        // If we wanted to create a larger navmesh we could triangulate these points but in our case we're just going
        // to treat them as tile-based.
        for (var x = 0; x < ChunkSize; x++)
        {
            for (var y = 0; y < ChunkSize; y++)
            {
                // Tile
                var tilePos = new Vector2i(x, y) + gridOrigin;
                tilePolys.Clear();

                var tile = _maps.GetTileRef(grid.Owner, grid.Comp, tilePos);
                var flags = tile.Tile.IsEmpty ? PathfindingBreadcrumbFlag.Space : PathfindingBreadcrumbFlag.None;
                // var isBorder = x < 0 || y < 0 || x == ChunkSize - 1 || y == ChunkSize - 1;

                tileEntities.Clear();
                available.Clear();
                if (size != 1 || occupied[x * ChunkSize + y])
                    _lookup.GetLocalEntitiesIntersecting(grid.Owner, tilePos, available,
                        flags: LookupFlags.Dynamic | LookupFlags.Static, gridComp: grid.Comp);
                foreach (var ent in available)
                {
                    if (!_fixturesQuery.TryGetComponent(ent, out var fixtures) || !IsBodyRelevant(fixtures))
                        continue;
                    var xform = _xformQuery.GetComponent(ent);
                    if (xform.ParentUid == grid.Owner && _maps.LocalToTile(grid.Owner, grid.Comp, xform.Coordinates) == tilePos)
                        tileEntities.Add(ent);
                }

                for (var subX = 0; subX < SubStep; subX++)
                {
                    for (var subY = 0; subY < SubStep; subY++)
                    {
                        var xOffset = x * SubStep + subX;
                        var yOffset = y * SubStep + subY;

                        // Subtile
                        var localPos = new Vector2(StepOffset + gridOrigin.X + x + (float) subX / SubStep, StepOffset + gridOrigin.Y + y + (float) subY / SubStep);
                        var collisionMask = 0x0;
                        var collisionLayer = 0x0;
                        var damage = 0f;

                        foreach (var ent in tileEntities)
                        {
                            if (!_fixturesQuery.TryGetComponent(ent, out var fixtures))
                                continue;

                            var colliding = false;

                            foreach (var fixture in fixtures.Fixtures.Values)
                            {
                                // Don't need to re-do it.
                                if (!fixture.Hard ||
                                    (collisionMask & fixture.CollisionMask) == fixture.CollisionMask &&
                                    (collisionLayer & fixture.CollisionLayer) == fixture.CollisionLayer)
                                {
                                    continue;
                                }

                                // Do an AABB check first as it's probably faster, then do an actual point check.
                                var intersects = false;

                                foreach (var proxy in fixture.Proxies)
                                {
                                    if (!proxy.AABB.Contains(localPos))
                                        continue;

                                    intersects = true;
                                    break;
                                }

                                if (!intersects ||
                                    !_xformQuery.TryGetComponent(ent, out var xform))
                                {
                                    continue;
                                }

                                if (!_fixtures.TestPoint(fixture.Shape, new Transform(xform.LocalPosition, xform.LocalRotation), localPos))
                                {
                                    continue;
                                }

                                collisionLayer |= fixture.CollisionLayer;
                                collisionMask |= fixture.CollisionMask;
                                colliding = true;
                            }

                            // If entity doesn't intersect this node (e.g. thindows) then ignore it.
                            if (!colliding)
                                continue;

                            if (_accessQuery.HasComponent(ent))
                            {
                                flags |= PathfindingBreadcrumbFlag.Access;
                            }

                            if (_doorQuery.HasComponent(ent))
                            {
                                flags |= PathfindingBreadcrumbFlag.Door;
                            }

                            if (_climbableQuery.HasComponent(ent))
                            {
                                flags |= PathfindingBreadcrumbFlag.Climb;
                            }

                            if (_destructibleQuery.TryGetComponent(ent, out var damageable))
                            {
                                damage += _destructible.DestroyedAt(ent, damageable).Float();
                            }
                        }

                        /*This is causing too many issues and I'd rather just ignore it until pathfinder refactor
                          to just get tiles at runtime.
                        if ((flags & PathfindingBreadcrumbFlag.Space) != 0x0)
                        {
                            // DebugTools.Assert(tileEntities.Count == 0);
                        }
                        */

                        var crumb = new PathfindingBreadcrumb()
                        {
                            Coordinates = new Vector2i(xOffset, yOffset),
                            Data = new PathfindingData(flags, collisionLayer, collisionMask, damage),
                        };

                        points[xOffset, yOffset] = crumb;
                    }
                }

                // Now we got tile data and we can get the polys
                var data = points[x * SubStep, y * SubStep].Data;
                var start = Vector2i.Zero;

                for (var i = 0; i < SubStep * SubStep; i++)
                {
                    var ix = i / SubStep;
                    var iy = i % SubStep;

                    var nextX = (i + 1) / SubStep;
                    var nextY = (i + 1) % SubStep;

                    // End point
                    if (iy == SubStep - 1 ||
                        !points[x * SubStep + nextX, y * SubStep + nextY].Data.Equals(data))
                    {
                        tilePolys.Add(new Box2i(start, new Vector2i(ix, iy)));

                        if (i < (SubStep * SubStep) - 1)
                        {
                            start = new Vector2i(nextX, nextY);
                            data = points[x * SubStep + nextX, y * SubStep + nextY].Data;
                        }
                    }
                }

                // Now combine the lines
                var anyCombined = true;

                while (anyCombined)
                {
                    anyCombined = false;

                    for (var i = 0; i < tilePolys.Count; i++)
                    {
                        var poly = tilePolys[i];
                        data = points[x * SubStep + poly.Left, y * SubStep + poly.Bottom].Data;

                        for (var j = i + 1; j < tilePolys.Count; j++)
                        {
                            var nextPoly = tilePolys[j];
                            var nextData = points[x * SubStep + nextPoly.Left, y * SubStep + nextPoly.Bottom].Data;

                            // Oh no, Combine
                            if (poly.Bottom == nextPoly.Bottom &&
                                poly.Top == nextPoly.Top &&
                                poly.Right + 1 == nextPoly.Left &&
                                data.Equals(nextData))
                            {
                                tilePolys.RemoveAt(j);
                                j--;
                                poly = new Box2i(poly.Left, poly.Bottom, poly.Right + 1, poly.Top);
                                anyCombined = true;
                            }
                        }

                        tilePolys[i] = poly;
                    }
                }

                // TODO: Can store a hash for each tile and check if the breadcrumbs match and avoid allocating these at all.
                var tilePoly = chunkPolys[x * ChunkSize + y];
                var polyOffset = gridOrigin + new Vector2(x, y);

                foreach (var poly in tilePolys)
                {
                    var box = new Box2((Vector2) poly.BottomLeft / SubStep + polyOffset,
                        (Vector2) (poly.TopRight + Vector2i.One) / SubStep + polyOffset);
                    var polyData = points[x * SubStep + poly.Left, y * SubStep + poly.Bottom].Data;

                    tilePoly.Add((box, polyData));
                }
            }
        }

        chunk.SavePoints(points);
        SendBreadcrumbs(chunk, grid);
    }

    /// <summary>
    /// Clears all of the polygons on a tile.
    /// </summary>
    private void ClearTilePolys(List<PathPoly> polys)
    {
        foreach (var poly in polys)
        {
            ClearPoly(poly);
        }

        polys.Clear();
    }

    /// <summary>
    /// Clears a polygon and invalidates its flags if anyone still has a reference to it.
    /// </summary>
    private void ClearPoly(PathPoly poly)
    {
        if (poly.HasNeighbors)
        {
            foreach (var neighbor in poly.Neighbors)
            {
                neighbor.Neighbors.Remove(poly);
            }

            poly.Neighbors.Clear();
        }

        poly.Data.Flags = PathfindingBreadcrumbFlag.Invalid;
    }

private void ClearOldPolys(
    GridPathfindingChunk chunk,
    EntityUid gridUid,
    int slot)
{
    var chunkPolys = chunk.Polygons;
    var bufferPolygons = _navBuffers[slot].Polygons;

    for (var x = 0; x < ChunkSize; x++)
    {
        for (var y = 0; y < ChunkSize; y++)
        {
            var index = x * ChunkSize + y;
            var polys = bufferPolygons[index];
            var existing = chunkPolys[index];

            var isEquivalent = polys.Count == existing.Count;

            if (isEquivalent)
            {
                for (var i = 0; i < existing.Count; i++)
                {
                    var ePoly = existing[i];
                    var poly = polys[i];

                    if (!ePoly.Box.Equals(poly.Box) ||
                        !ePoly.Data.IsEquivalent(poly.Data))
                    {
                        isEquivalent = false;
                        break;
                    }

                    ePoly.Data.Damage = poly.Data.Damage;
                }
            }

            if (isEquivalent)
                continue;

            ClearTilePolys(existing);

            foreach (var poly in polys)
            {
                existing.Add(new PathPoly(
                    gridUid,
                    chunk.Origin,
                    GetIndex(x, y),
                    poly.Box,
                    poly.Data));
            }
        }
    }
}

    private void BuildNavmesh(GridPathfindingChunk chunk, Entity<GridPathfindingComponent> pathfinding)
    {

        var chunkPolys = chunk.Polygons;
        var component = pathfinding.Comp;
        component.Chunks.TryGetValue(chunk.Origin + new Vector2i(-1, 0), out var leftChunk);
        component.Chunks.TryGetValue(chunk.Origin + new Vector2i(0, -1), out var bottomChunk);
        component.Chunks.TryGetValue(chunk.Origin + new Vector2i(1, 0), out var rightChunk);
        component.Chunks.TryGetValue(chunk.Origin + new Vector2i(0, 1), out var topChunk);

        // Now we can get the neighbors for our tile polys
        for (var x = 0; x < ChunkSize; x++)
        {
            for (var y = 0; y < ChunkSize; y++)
            {
                var index = GetIndex(x, y);
                var tile = chunkPolys[index];

                for (byte i = 0; i < tile.Count; i++)
                {
                    var poly = tile[i];
                    var enlarged = poly.Box.Enlarged(StepOffset);

                    // Shouldn't need to wraparound as previous neighbors would've handled us.
                    for (var j = (byte) (i + 1); j < tile.Count; j++)
                    {
                        var neighbor = tile[j];
                        var enlargedNeighbor = neighbor.Box.Enlarged(StepOffset);
                        var overlap = Box2.Area(enlarged.Intersect(enlargedNeighbor));

                        // Need to ensure they intersect by at least 2 tiles.
                        if (overlap <= 0.5f / SubStep)
                            continue;

                        AddNeighbors(poly, neighbor);
                    }

                    // TODO: Get neighbor tile polys
                    for (var ix = -1; ix <= 1; ix++)
                    {
                        for (var iy = -1; iy <= 1; iy++)
                        {
                            if (ix != 0 && iy != 0)
                                continue;

                            var neighborX = x + ix;
                            var neighborY = y + iy;
                            var neighborIndex = GetIndex(neighborX, neighborY);
                            List<PathPoly> neighborTile;

                            if (neighborX < 0)
                            {
                                if (leftChunk == null)
                                    continue;

                                neighborX = ChunkSize - 1;
                                neighborIndex = GetIndex(neighborX, neighborY);
                                neighborTile = leftChunk.Polygons[neighborIndex];
                            }
                            else if (neighborY < 0)
                            {
                                if (bottomChunk == null)
                                    continue;

                                neighborY = ChunkSize - 1;
                                neighborIndex = GetIndex(neighborX, neighborY);
                                neighborTile = bottomChunk.Polygons[neighborIndex];
                            }
                            else if (neighborX >= ChunkSize)
                            {
                                if (rightChunk == null)
                                    continue;

                                neighborX = 0;
                                neighborIndex = GetIndex(neighborX, neighborY);
                                neighborTile = rightChunk.Polygons[neighborIndex];
                            }
                            else if (neighborY >= ChunkSize)
                            {
                                if (topChunk == null)
                                    continue;

                                neighborY = 0;
                                neighborIndex = GetIndex(neighborX, neighborY);
                                neighborTile = topChunk.Polygons[neighborIndex];
                            }
                            else
                            {
                                neighborTile = chunkPolys[neighborIndex];
                            }

                            for (byte j = 0; j < neighborTile.Count; j++)
                            {
                                var neighbor = neighborTile[j];
                                var enlargedNeighbor = neighbor.Box.Enlarged(StepOffset);
                                var overlap = Box2.Area(enlarged.Intersect(enlargedNeighbor));

                                // Need to ensure they intersect by at least 2 tiles.
                                if (overlap <= 0.5f / SubStep)
                                    continue;

                                AddNeighbors(poly, neighbor);
                            }
                        }
                    }
                }
            }
        }

        // Log.Debug($"Built navmesh in {sw.Elapsed.TotalMilliseconds}ms");
        SendPolys(chunk, pathfinding, chunkPolys);
    }

    private void AddNeighbors(PathPoly polyA, PathPoly polyB)
    {
        DebugTools.Assert((polyA.Data.Flags & PathfindingBreadcrumbFlag.Invalid) == 0x0);
        DebugTools.Assert((polyB.Data.Flags & PathfindingBreadcrumbFlag.Invalid) == 0x0);
        polyA.Neighbors.Add(polyB);
        polyB.Neighbors.Add(polyA);
    }
}
