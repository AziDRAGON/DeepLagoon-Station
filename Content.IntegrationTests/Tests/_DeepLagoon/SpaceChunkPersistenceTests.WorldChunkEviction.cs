using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server.Worldgen.Components;
using Content.Server.Worldgen.Components.Carvers;
using Content.Server.Worldgen.Components.Debris;
using Content.Server.Worldgen.Systems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    private static Queue<(EntityUid Id, TimeSpan Due)> ChunkChecks(WorldControllerSystem system) =>
        (Queue<(EntityUid, TimeSpan)>) typeof(WorldControllerSystem).GetField("_chunkChecks", Private)!.GetValue(system)!;

    private static void ExpireChunkChecks(WorldControllerSystem system, TimeSpan now)
    {
        var checks = ChunkChecks(system);
        var expire = typeof(WorldControllerSystem).GetMethod("EvictUnusedChunks", Private)!
            .CreateDelegate<Action<TimeSpan>>(system);
        var limit = checks.Count;
        // Even a single deletion can consume a whole slice on a cold machine.
        while (limit-- > 0 && checks.TryPeek(out var entry) && entry.Due <= now)
            expire(now);
    }

    [Test]
    public async Task EmptyWorldChunksReleaseTheirIndexAndRebuildTheSameBiomeAndNoise()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var chunks = em.System<WorldControllerSystem>();
            var world = em.AddComponent<WorldControllerComponent>(map.MapUid);
            var biomes = em.AddComponent<BiomeSelectionComponent>(map.MapUid);
#pragma warning disable RA0002 // Configure the test map's biome as a prototype would.
            biomes.Biomes.Add("AsteroidsStandard");
#pragma warning restore RA0002
            var noise = em.System<NoiseIndexSystem>();
            var cell = new Vector2i(-42, 17);
            var point = new Vector2(-41.71f, 17.44f);
            var before = chunks.GetOrCreateChunk(cell, map.MapUid)!.Value;
            var density = noise.Evaluate(before, "DensityUnclipped", point);
            var carver = noise.Evaluate(before, "Carver", point);
            Assert.That(em.HasComponent<NoiseRangeCarverComponent>(before), Is.True);
            Assert.That(em.HasComponent<NoiseDrivenDebrisSelectorComponent>(before), Is.True);
            var now = pair.Server.ResolveDependency<IGameTiming>().RealTime;
            ExpireChunkChecks(chunks, now);
            Assert.That(em.EntityExists(before), Is.True);
            ExpireChunkChecks(chunks, now + TimeSpan.FromMinutes(3));
            Assert.That(em.EntityExists(before), Is.False);
            Assert.That(chunks.TryGetExistingChunk(cell, world, out _), Is.False);
            var after = chunks.GetOrCreateChunk(cell, map.MapUid)!.Value;
            Assert.That(after, Is.Not.EqualTo(before));
            Assert.That(chunks.TryGetExistingChunk(cell, world, out var current), Is.True);
            Assert.That(current, Is.EqualTo(after));
            Assert.That(em.HasComponent<NoiseRangeCarverComponent>(after), Is.True);
            Assert.That(em.HasComponent<NoiseDrivenDebrisSelectorComponent>(after), Is.True);
            Assert.That(noise.Evaluate(after, "Carver", point), Is.EqualTo(carver));
            Assert.That(noise.Evaluate(after, "DensityUnclipped", point), Is.EqualTo(density));
            em.DeleteEntity(map.MapUid);
            ExpireChunkChecks(chunks, now + TimeSpan.FromMinutes(6));
            Assert.That(em.EntityExists(after), Is.False, "Nullspace markers must not outlive a removed map.");
        });
    }

    [Test]
    public async Task WorldChunkEvictionPreservesDemandOwnershipReservationsAndUnknownContents()
    {
        await using var pair = await StartHarness();
        var map = await pair.CreateTestMap();
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var chunks = em.System<WorldControllerSystem>();
            var world = em.AddComponent<WorldControllerComponent>(map.MapUid);
            var checks = ChunkChecks(chunks);
            var requests = (Dictionary<EntityUid, Dictionary<Vector2i, List<EntityUid>>>)
                typeof(WorldControllerSystem).GetField("_chunksToLoad", Private)!.GetValue(chunks)!;
            try
            {
                EntityUid Cell(int x) => chunks.GetOrCreateChunk(new Vector2i(x, 0), map.MapUid)!.Value;
                var active = Cell(1);
                var wanted = Cell(2);
                var owned = Cell(3);
                var reserved = Cell(4);
                var parent = Cell(5);
                var modified = Cell(6);
                var empty = Cell(7);
                em.AddComponent<LoadedChunkComponent>(active);
                requests[map.MapUid] = new() { [new Vector2i(2, 0)] = [map.Grid.Owner] };
#pragma warning disable RA0002 // Reproduce a live owner and a cold reservation without rolling random debris.
                em.AddComponent<DebrisFeaturePlacerControllerComponent>(owned).OwnedDebris.Add(Vector2.Zero, map.Grid.Owner);
                em.AddComponent<DebrisFeaturePlacerControllerComponent>(reserved).OwnedDebris.Add(Vector2.Zero, null);
#pragma warning restore RA0002
                var child = em.SpawnEntity(null, new EntityCoordinates(parent, Vector2.Zero));
                em.AddComponent<Robust.Shared.Spawners.TimedDespawnComponent>(modified);
                var now = pair.Server.ResolveDependency<IGameTiming>().RealTime;
                ExpireChunkChecks(chunks, now + TimeSpan.FromMinutes(3));
                Assert.That(em.EntityExists(empty), Is.False);
                foreach (var kept in new[] { active, wanted, owned, reserved, parent, child, modified })
                    Assert.That(em.EntityExists(kept), Is.True, $"Lost protected entity {kept}");
                Assert.That(world.Chunks.Count, Is.EqualTo(6));
                em.RemoveComponent<LoadedChunkComponent>(active);
                requests.Remove(map.MapUid);
                ExpireChunkChecks(chunks, now + TimeSpan.FromMinutes(6));
                Assert.That(em.EntityExists(active), Is.False);
                Assert.That(em.EntityExists(wanted), Is.False);
                Assert.That(world.Chunks.Count, Is.EqualTo(4));
            }
            finally
            {
                requests.Remove(map.MapUid);
                checks.Clear(); // The native test server reuses the clock between cases.
            }
        });
    }
}
