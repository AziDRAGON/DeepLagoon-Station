using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Content.Server._DeepLagoon.SpaceChunks;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;

namespace Content.Tests.Server;

[TestFixture]
public sealed class SpaceChunkDemandTests
{
    internal sealed class World
    {
        public readonly SpaceChunkSystem System = new();
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly IDictionary _cold;
        private readonly Dictionary<(EntityUid, Vector2i), HashSet<Guid>> _cells;
        private readonly Dictionary<Guid, LinkedListNode<Guid>> _requested;
        private readonly LinkedList<Guid> _queue;
        private readonly Type _regionType;
        public readonly List<(EntityUid, Box2)> Areas;
        public readonly Action Query;

        public World(IEqualityComparer<(EntityUid, Vector2i)> comparer = null)
        {
            var type = typeof(SpaceChunkSystem);
            object Field(string name) => type.GetField(name, Fields)!.GetValue(System)!;
            _cold = (IDictionary)Field("_cold");
            _regionType = _cold.GetType().GetGenericArguments()[1];
            _cells = new(comparer);
            type.GetField("_coldCells", Fields)!.SetValue(System, _cells);
            Areas = (List<(EntityUid, Box2)>)Field("_demand");
            _requested = (Dictionary<Guid, LinkedListNode<Guid>>)Field("_requested");
            _queue = (LinkedList<Guid>)Field("_requestQueue");
            Query = type.GetMethod("RequestDemandedRegions", Fields)!.CreateDelegate<Action>(System);
        }

        public Guid Add(int map, Box2 bounds)
        {
            var region = Activator.CreateInstance(_regionType)!;
            var id = new Guid(_cold.Count + 1, 0, 0, new byte[8]);
            var mapId = new EntityUid(map);
            _regionType.GetField("Map")!.SetValue(region, mapId);
            _regionType.GetField("Bounds")!.SetValue(region, bounds);
            _cold.Add(id, region);
            var min = Content.Server.Worldgen.WorldGen.WorldToChunkCoords(bounds.BottomLeft).Floored();
            var max = Content.Server.Worldgen.WorldGen.WorldToChunkCoords(bounds.TopRight).Floored();
            for (var x = min.X; x <= max.X; x++)
            for (var y = min.Y; y <= max.Y; y++)
            {
                var cell = (mapId, new Vector2i(x, y));
                if (!_cells.TryGetValue(cell, out var ids))
                    _cells.Add(cell, ids = new());
                ids.Add(id);
            }
            return id;
        }

        public Guid[] Queued => _queue.ToArray();
        public void Reset()
        {
            _requested.Clear();
            _queue.Clear();
        }

        public void Prequeue(Guid id)
        {
            _requested.Add(id, _queue.AddLast(id));
        }

        public void ReferenceQuery()
        {
            var find = typeof(SpaceChunkSystem).GetMethod("FindCold", Fields)!.CreateDelegate<Action<EntityUid, Box2>>(System);
            var found = (HashSet<Guid>)typeof(SpaceChunkSystem).GetField("_candidates", Fields)!.GetValue(System)!;
            foreach (var (map, area) in Areas)
            {
                find(map, area);
                foreach (var id in found)
                    if (!_requested.ContainsKey(id))
                        Prequeue(id);
            }
        }
    }

    [Test]
    public void RepeatedUrgentPromotionKeepsOnePhysicalQueueEntry()
    {
        var world = new World();
        var id = world.Add(1, new Box2(0, 0, 16, 16));
        var type = typeof(SpaceChunkSystem);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var request = type.GetMethod("RequestRegion", flags)!.CreateDelegate<Action<Guid, bool>>(world.System);
        request(id, false);
        for (var i = 0; i < 1000; i++) request(id, i % 2 == 0);
        var urgent = (LinkedList<Guid>)type.GetField("_urgentRequestQueue", flags)!.GetValue(world.System)!;
        Assert.That(world.Queued, Is.Empty);
        Assert.That(urgent, Is.EqualTo(new[] { id }));
    }

    [Test]
    public void OverlappingRadarsPreserveRequestOrderAcrossMapsAndPasses()
    {
        var world = new World();
        var a = new EntityUid(1);
        var b = new EntityUid(2);
        // Insert in a different order than an X-then-Y cell walk.
        var late = world.Add(1, new Box2(82, 72, 90, 80));
        var across = world.Add(1, new Box2(-20, -20, 20, 20));
        var first = world.Add(1, new Box2(-120, -120, -110, -110));
        var sameCell = world.Add(1, new Box2(4, 4, 10, 10));
        var otherMap = world.Add(2, new Box2(4, 4, 10, 10));
        var fallbackOnly = world.Add(2, new Box2(520, 20, 540, 30));
        for (var i = 0; i < 32; i++)
            world.Add(1, new Box2(20000 + i, 0, 20001 + i, 1));
        world.Areas.Add((a, new Box2(-126, -126, 40, 40)));
        world.Areas.Add((b, new Box2(-126, -126, 40, 40)));
        world.Areas.Add((a, new Box2(0, 0, 125, 125)));
        world.Areas.Add((a, new Box2(0, 0, 125, 125)));
        world.Areas.Add((b, new Box2(-8192, -8192, 8192, 8192)));
        world.Prequeue(sameCell);
        world.ReferenceQuery();
        var expected = world.Queued;
        Assert.That(expected, Is.EqualTo(new[] { sameCell, across, first, otherMap, late, fallbackOnly }));
        world.Reset();
        world.Prequeue(sameCell);
        world.Query();
        world.Query();
        Assert.That(world.Queued, Is.EqualTo(expected));
        world.Reset();
        world.Areas.Reverse();
        var newlyCold = world.Add(1, new Box2(15, 15, 25, 25));
        world.ReferenceQuery();
        expected = world.Queued;
        world.Reset();
        world.Query();
        Assert.That(world.Queued, Is.EqualTo(expected));
        Assert.That(expected, Does.Contain(newlyCold));
    }

    [Test]
    public void WideAreasMergeOnlyCompleteCoverageWithinTheSameMapAndPass()
    {
        var world = new World();
        var a = new EntityUid(1);
        var b = new EntityUid(2);
        var upper = world.Add(1, new Box2(2000, 1000, 2010, 1010));
        var lower = world.Add(1, new Box2(-2000, -2000, -1990, -1990));
        var outsideUnion = world.Add(1, new Box2(-2000, 8000, -1990, 8010));
        var gap = world.Add(1, new Box2(-2000, 12000, -1990, 12010));
        var otherMap = world.Add(2, new Box2(-2000, -2000, -1990, -1990));

        world.Areas.Add((a, new Box2(-4000, -4000, 4000, 0)));
        world.Areas.Add((b, new Box2(-4000, -4000, 4000, 0)));
        world.Areas.Add((a, new Box2(-4000, -2000, 4000, 4000)));
        world.Areas.Add((a, new Box2(-4000, -3000, 4000, 3000)));
        world.Areas.Add((a, new Box2(0, 1000, 8000, 9000)));
        world.Areas.Add((a, new Box2(-4000, 7000, 0, 9000)));
        world.Areas.Add((a, new Box2(-4000, 16000, 0, 20000)));
        world.Areas.Add((a, new Box2(-4000, 11000, 0, 13000)));
        world.ReferenceQuery();
        var expected = world.Queued;
        Assert.That(expected, Is.EqualTo(new[] { lower, otherMap, upper, outsideUnion, gap }));

        world.Reset();
        world.Query();
        Assert.That(world.Queued, Is.EqualTo(expected));

        world.Reset();
        var newlyCold = world.Add(1, new Box2(-1000, -1000, -990, -990));
        world.Query();
        Assert.That(world.Queued, Is.EqualTo(new[] { lower, newlyCold, otherMap, upper, outsideUnion, gap }));
    }

    private sealed class CellCounter : IEqualityComparer<(EntityUid, Vector2i)>
    {
        public readonly HashSet<(EntityUid, Vector2i)> Keys = new();
        public int Probes;

        public int GetHashCode((EntityUid, Vector2i) key)
        {
            Probes++;
            Keys.Add(key);
            return key.GetHashCode();
        }

        public bool Equals((EntityUid, Vector2i) a, (EntityUid, Vector2i) b) => a.Equals(b);

        public void Reset()
        {
            Keys.Clear();
            Probes = 0;
        }
    }

    [TestCase(-64)]
    [TestCase(0)]
    [TestCase(64)]
    public void IndexedPassProbesEachMapCellOnce(int boundaryCell)
    {
        var counter = new CellCounter();
        var world = new World(counter);
        var random = new Random(87);
        var y = boundaryCell * Content.Server.Worldgen.WorldGen.ChunkSize;
        for (var i = 0; i < 180; i++)
        {
            var left = random.Next(-900, 900);
            var bottom = y + random.Next(-600, 600);
            world.Add(1 + i % 2, new Box2(left, bottom, left + random.Next(8, 320), bottom + random.Next(8, 320)));
        }

        for (var i = 0; i < 30; i++)
        {
            var left = random.Next(-900, 0);
            var bottom = y + random.Next(-600, 200);
            world.Areas.Add((new EntityUid(1 + i % 2), new Box2(left, bottom, left + 900, bottom + 640)));
        }

        counter.Reset();
        world.ReferenceQuery();
        var cells = counter.Keys.ToArray();
        var queue = world.Queued;
        Assert.That(counter.Probes, Is.GreaterThan(cells.Length));
        world.Reset();
        counter.Reset();
        world.Query();
        Assert.That(world.Queued, Is.EqualTo(queue));
        Assert.That(counter.Keys, Is.EquivalentTo(cells));
        Assert.That(counter.Probes, Is.EqualTo(cells.Length));
    }
}
