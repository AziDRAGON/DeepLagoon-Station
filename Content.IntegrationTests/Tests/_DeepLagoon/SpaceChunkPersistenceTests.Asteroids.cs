using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.SpaceChunks;
using Content.Server.Worldgen.Components;
using Content.Server.Worldgen.Components.Debris;
using Content.Server.Worldgen.Systems;
using Content.Server.Worldgen.Systems.Debris;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._DeepLagoon;

public sealed partial class SpaceChunkPersistenceTests
{
    [Test]
    public async Task RestoreAsteroidsAtCapacityPreservesSavedCargo()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var cfg = pair.Server.CfgMan;
        var old = cfg.GetCVar(SpaceChunkCVars.AsteroidLimit);
        try
        {
            await pair.Server.WaitAssertion(() =>
            {
                em.AddComponent<WorldControllerComponent>(map.MapUid);
                em.AddComponent<WorldgenAsteroidComponent>(map.Grid);
                var cargo = em.SpawnEntity("Crowbar", map.GridCoords);
                em.System<MetaDataSystem>().SetEntityName(cargo, "DL-asteroid-cargo");
                Assert.That(em.System<SpaceChunkSystem>().TrackedRoots, Is.EqualTo(1));
                ExpireIdle(em);
            });
            await Pump(pair, () => !em.EntityExists(map.Grid) && em.System<SpaceChunkSystem>().SleepingRegions == 1);
            await pair.Server.WaitAssertion(() =>
            {
                cfg.SetCVar(SpaceChunkCVars.AsteroidLimit, 0);
                Assert.That(em.System<DebrisFeaturePlacerSystem>().ResidentAsteroids, Is.Zero);
                em.System<SpaceChunkSystem>().PrepareArrival(new EntityCoordinates(map.MapUid, Vector2.Zero), 64);
            });
            await Pump(pair, () => em.System<SpaceChunkSystem>().SleepingRegions == 0);
            await pair.Server.WaitAssertion(() =>
            {
                var system = em.System<DebrisFeaturePlacerSystem>();
                Assert.That(system.ResidentAsteroids, Is.EqualTo(1));
                Assert.That(system.CanGenerateAsteroid(), Is.False);
                var grid = em.GetComponent<TransformComponent>(Named(em, "DL-asteroid-cargo")).GridUid;
                Assert.That(em.HasComponent<WorldgenAsteroidComponent>(grid), Is.True);
            });
        }
        finally
        {
            await pair.Server.WaitPost(() => cfg.SetCVar(SpaceChunkCVars.AsteroidLimit, old));
        }
        await Finish(pair, disk);
    }

    [Test]
    public async Task ResidentAsteroidLimitDefersAndResumesWithoutBlockingWrecks()
    {
        await using var pair = await StartHarness();
        await using var disk = await UseDisk(pair);
        var map = await pair.CreateTestMap();
        var other = await pair.CreateTestMap();
        var em = pair.Server.EntMan;
        var cfg = pair.Server.CfgMan;
        var old = cfg.GetCVar(SpaceChunkCVars.AsteroidLimit);
        EntityUid chunk = default;
        try
        {
            await pair.Server.WaitAssertion(() =>
            {
                var system = em.System<DebrisFeaturePlacerSystem>();
                var prototypes = pair.Server.ResolveDependency<IPrototypeManager>();
                const string chunkProto = "DLReservedAsteroidChunk";
                if (!prototypes.HasIndex<EntityPrototype>(chunkProto))
                {
                    prototypes.LoadString("""
                        - type: entity
                          id: DLReservedAsteroidChunk
                          parent: WorldChunk
                          components:
                          - type: DebrisFeaturePlacerController
                            densityNoiseChannel: DensityHigh
                            randomCancelChance: 0
                            safetyZoneRadius: 0
                          - type: SimpleDebrisSelector
                            debrisTable:
                            - id: NFAsteroidDebrisSmall
                        """);
                    prototypes.ResolveResults();
                }
                Assert.That(SpaceChunkCVars.AsteroidLimit.DefaultValue, Is.EqualTo(1000));
                cfg.SetCVar(SpaceChunkCVars.AsteroidLimit, 1);
                var resident = em.SpawnEntity("NFAsteroidIceDebrisExtraGigantic", new EntityCoordinates(other.MapUid, Vector2.Zero));
                em.System<SharedMapSystem>().SetPaused(other.MapId, true);
                Assert.That(system.ResidentAsteroids, Is.EqualTo(1));
                em.DeleteEntity(map.Grid);
                var world = em.AddComponent<WorldControllerComponent>(map.MapUid);
#pragma warning disable RA0002
                world.ChunkProto = chunkProto;
#pragma warning restore RA0002
                chunk = em.System<WorldControllerSystem>().GetOrCreateChunk(Vector2i.Zero, map.MapUid)!.Value;
                em.AddComponent<LoadedChunkComponent>(chunk);
                Assert.That(em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk).OwnedDebris, Is.Empty);
                var wreck = em.SpawnEntity("NFWreckDebrisSmall", new EntityCoordinates(map.MapUid, new Vector2(1024, 1024)));
                Assert.That(system.ResidentWrecks, Is.EqualTo(1));
                Assert.That(system.ResidentAsteroids, Is.EqualTo(1));
                em.QueueDeleteEntity(resident);
                Assert.That(system.CanGenerateAsteroid(), Is.False);
                Assert.That(em.EntityExists(wreck), Is.True);

                // Isolate a paused placement from WorldController's periodic
                // unload of unobserved maps. Unloading cancels the roll by design.
                em.System<SharedMapSystem>().SetPaused(map.MapId, true);
                cfg.SetCVar(SpaceChunkCVars.AsteroidLimit, 2);
                system.Update(0f);
                Assert.That(system.ResidentAsteroids, Is.EqualTo(1));
                cfg.SetCVar(SpaceChunkCVars.AsteroidLimit, 1);
                em.System<SharedMapSystem>().SetPaused(map.MapId, false);
            });
            await pair.RunTicksSync(3);
            await pair.Server.WaitAssertion(() =>
            {
                var system = em.System<DebrisFeaturePlacerSystem>();
                Assert.That(system.ResidentAsteroids, Is.EqualTo(1));
                var owned = em.GetComponent<DebrisFeaturePlacerControllerComponent>(chunk).OwnedDebris;
                Assert.That(owned.Count, Is.EqualTo(1), "The deferred roll must resume after the resident is deleted.");
                var grid = owned.Values.Single()!.Value;
                var transform = em.System<SharedTransformSystem>();
                transform.SetLocalPosition(grid, new Vector2(12, 21));
                transform.SetLocalPosition(grid, new Vector2(13, 22));
                var owner = em.GetComponent<OwnedDebrisComponent>(grid);
                var current = em.GetComponent<DebrisFeaturePlacerControllerComponent>(owner.OwningController);
                Assert.That(current.OwnedDebris[owner.LastKey], Is.EqualTo(grid));
                Assert.That(current.OwnedDebris.Values.Count(value => value == grid), Is.EqualTo(1));
                em.DeleteEntity(grid);
                Assert.That(current.OwnedDebris.Values, Does.Not.Contain(grid));
                Assert.That(system.CanGenerateAsteroid(), Is.True);
            });
        }
        finally
        {
            await pair.Server.WaitPost(() => cfg.SetCVar(SpaceChunkCVars.AsteroidLimit, old));
        }
        await Finish(pair, disk);
    }
}
