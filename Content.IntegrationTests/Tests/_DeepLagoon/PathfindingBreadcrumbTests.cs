using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Generic;
using System.Threading.Tasks;
using Content.Server.NPC.Pathfinding;
using Content.Shared.NPC;
using Content.Shared.Physics;
using Robust.Shared.EntitySerialization.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Utility;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class PathfindingBreadcrumbTests
{
    private sealed class UnavailableWorkers : TaskScheduler
    {
        public int Queued;
        public override int MaximumConcurrencyLevel => 2;
        protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
        protected override bool TryExecuteTaskInline(Task task, bool previouslyQueued) => false;
        protected override void QueueTask(Task task)
        {
            Queued++;
            throw new InvalidOperationException("Navigation must not wait for a busy worker pool for four chunks.");
        }
    }

    [Test]
    public async Task SmallMeshBatchWorksWithoutAvailableWorkersAndPreservesObstacles()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        var world = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var floor = new Tile(pair.Server.ResolveDependency<ITileDefinitionManager>()["FloorSteel"].TileId);
            maps.SetTiles(world.Grid, world.Grid.Comp, (from x in Enumerable.Range(0, 16)
                from y in Enumerable.Range(0, 16) select (new Vector2i(x, y), floor)).ToList());
            entities.SpawnEntity("WallSolid", new EntityCoordinates(world.Grid, new System.Numerics.Vector2(.5f, .5f)));
            entities.SpawnEntity("Airlock", new EntityCoordinates(world.Grid, new System.Numerics.Vector2(1.5f, .5f)));
            entities.SpawnEntity("Table", new EntityCoordinates(world.Grid, new System.Numerics.Vector2(2.5f, .5f)));
            var component = entities.EnsureComponent<GridPathfindingComponent>(world.Grid);
            var pathfinding = entities.System<PathfindingSystem>();
#pragma warning disable RA0002 // Isolate the actual mesh scheduler from unrelated startup grids.
            var query = entities.AllEntityQueryEnumerator<GridPathfindingComponent>();
            while (query.MoveNext(out _, out var other)) pathfinding.ClearDirtyNavChunks(other);
            foreach (var origin in new[] { new Vector2i(0, 0), new(1, 0), new(0, 1), new(1, 1) })
                pathfinding.MarkDirtyNavChunk(world.Grid, component, origin);
            component.NextUpdate = TimeSpan.Zero;
#pragma warning restore RA0002
            var scheduler = new UnavailableWorkers();
            typeof(PathfindingSystem).GetMethod("UpdateGrid", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(pathfinding, new object[] { new ParallelOptions { TaskScheduler = scheduler } });
            Assert.That(scheduler.Queued, Is.Zero);
            Assert.That(component.DirtyChunks, Is.Empty);
            var points = component.Chunks[new Vector2i(0, 0)].Points;
            Assert.That(points[2, 2].Data.CollisionLayer & (int)CollisionGroup.Impassable, Is.Not.Zero);
            Assert.That(points[6, 2].Data.Flags.HasFlag(PathfindingBreadcrumbFlag.Door), Is.True);
            Assert.That(points[10, 2].Data.Flags.HasFlag(PathfindingBreadcrumbFlag.Climb), Is.True);
            Assert.That(points[14, 2].Data.IsFreeSpace, Is.True);

            var first = component.Chunks[Vector2i.Zero];
            var wall = first.Polygons[0].First(poly => (poly.Data.CollisionLayer & (int) CollisionGroup.Impassable) != 0);
            // Reuse slot zero for an open chunk. Neither the live polygon nor the saved
            // overlay of the original chunk may alias the batch's scratch space.
            pathfinding.MarkDirtyNavChunk(world.Grid, component, new Vector2i(1, 1));
            component.NextUpdate = TimeSpan.Zero;
            typeof(PathfindingSystem).GetMethod("UpdateGrid", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(pathfinding, new object[] { new ParallelOptions { TaskScheduler = scheduler } });
            Assert.That(component.DirtyChunks, Is.Empty);
            Assert.That(first.Points, Is.EqualTo(points));
            Assert.That(first.Polygons[0], Does.Contain(wall));
            Assert.That(wall.IsValid(), Is.True);
            Assert.That(component.Chunks[new Vector2i(1, 1)].Points[2, 2].Data.IsFreeSpace, Is.True);
        });
        await pair.CleanReturnAsync();
    }

    [Test, Explicit("Reproduction benchmark on the carrier from the slow navigation reports.")]
    public async Task CarrierBreadcrumbBenchmark()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Connected = false, Destructive = true });
        await pair.Server.WaitAssertion(() =>
        {
            var entities = pair.Server.EntMan;
            var maps = entities.System<SharedMapSystem>();
            var map = maps.CreateMap(out var mapId);
            maps.SetPaused(mapId, true);
            try
            {
                Assert.That(entities.System<MapLoaderSystem>().TryLoadGrid(mapId,
                    new ResPath("/Maps/_Mono/POI/Dungeons/derelictjupiter.yml"), out var loaded), Is.True);
                var grid = loaded!.Value;
                var bounds = grid.Comp.LocalAABB;
                var chunks = (from x in Enumerable.Range((int)Math.Floor(bounds.Left / 8), (int)Math.Ceiling(bounds.Right / 8) - (int)Math.Floor(bounds.Left / 8))
                    from y in Enumerable.Range((int)Math.Floor(bounds.Bottom / 8), (int)Math.Ceiling(bounds.Top / 8) - (int)Math.Floor(bounds.Bottom / 8))
                    select new GridPathfindingChunk { Origin = new Vector2i(x, y) }).ToArray();
                var navigation = entities.System<PathfindingSystem>();
                var build = typeof(PathfindingSystem).GetMethod("BuildBreadcrumbs", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .CreateDelegate<Action<GridPathfindingChunk, Entity<MapGridComponent>, int>>(navigation);
                // An optional private reproduction assembly can supply the old
                // implementation so random map-init spawns cannot invalidate A/B.
                var reference = typeof(PathfindingSystem).GetMethod("BuildBreadcrumbsReference", BindingFlags.Instance | BindingFlags.NonPublic)?
                    .CreateDelegate<Action<GridPathfindingChunk, Entity<MapGridComponent>>>(navigation);
                if (reference != null)
                {
                    var differences = 0;
                    foreach (var chunk in chunks)
                    {
                        var expected = new GridPathfindingChunk { Origin = chunk.Origin };
                        reference(expected, grid);
                        build(chunk, grid, 0);
                        var oldPoints = expected.Points;
                        var newPoints = chunk.Points;
                        for (var x = 0; x < oldPoints.GetLength(0); x++)
                        for (var y = 0; y < oldPoints.GetLength(1); y++)
                        {
                            if (oldPoints[x, y].Equals(newPoints[x, y])) continue;
                            if (differences++ < 10)
                                TestContext.Out.WriteLine($"NAV_DIFF {chunk.Origin} {x},{y}: old={JsonSerializer.Serialize(expected.Points[x,y], new JsonSerializerOptions { IncludeFields=true })} new={JsonSerializer.Serialize(chunk.Points[x,y], new JsonSerializerOptions { IncludeFields=true })}");
                        }
                    }
                    Assert.That(differences, Is.Zero, "Conservative candidate collection must preserve every navigation point in the same world.");
                }
                for (var pass = 0; pass < 7; pass++)
                {
                    var elapsed = new double[chunks.Length];
                    var allocated = 0L;
                    var signature = new StringBuilder();
                    foreach (var (chunk, i) in chunks.Select((chunk, i) => (chunk, i)))
                    {
                        var before = GC.GetAllocatedBytesForCurrentThread();
                        var started = Stopwatch.GetTimestamp();
                        build(chunk, grid, 0);
                        elapsed[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                        allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                        foreach (var point in chunk.Points)
                            signature.Append(CultureInfo.InvariantCulture, $"{point.Data.Flags}:{point.Data.CollisionLayer}:{point.Data.CollisionMask}:{point.Data.Damage};");
                    }
                    TestContext.Out.WriteLine("NAV_CARRIER_BENCH " + JsonSerializer.Serialize(new
                    {
                        pass, chunks = chunks.Length, elapsed_ms = elapsed.Sum(), max_chunk_ms = elapsed.Max(),
                        allocated_bytes = allocated, signature = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature.ToString())))
                    }));
                }
            }
            finally { entities.DeleteEntity(map); }
        });
        await pair.CleanReturnAsync();
    }
}
