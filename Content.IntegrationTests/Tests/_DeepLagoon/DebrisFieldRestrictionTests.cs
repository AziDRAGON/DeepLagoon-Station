using System.Numerics;
using System.Threading.Tasks;
using Content.Server._DeepLagoon.SpaceEnvironment;
using Content.Shared._DeepLagoon.SpaceEnvironment;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;

namespace Content.IntegrationTests.Tests._DeepLagoon;

[TestFixture, NonParallelizable]
public sealed class DebrisFieldRestrictionTests
{
    [Test]
    public async Task OrdinaryScrapIsRejectedOutsideFieldsWhileSpecialEncountersStillSpawn()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Destructive = true, Connected = false });
        await pair.Server.WaitAssertion(() =>
        {
            var em = pair.Server.EntMan;
            var map = em.System<SharedMapSystem>().CreateMap();
            var debris = em.System<OrbitalDebrisSystem>();
            Assert.That(debris.SpawnPile(map, Vector2.Zero, new Vector2(0, 1000), 1), Is.Null,
                "A map without a configured environment has no debris field");
            em.EnsureComponent<SpaceEnvironmentComponent>(map).Definition = new SectorDefinition
            {
                Planets = new() { new SectorPlanet { X = 40000 } },
                Regions = new()
                {
                    new SpaceRegion { X = 5000, Radius = 1500, Kind = SpaceRegionKind.Debris },
                    new SpaceRegion { X = 15000, Radius = 1500, Kind = SpaceRegionKind.Asteroids },
                    new SpaceRegion { X = 25000, Radius = 1500, Kind = SpaceRegionKind.Plasma },
                    new SpaceRegion { X = 35000, Radius = 1500, Kind = SpaceRegionKind.Dust },
                    new SpaceRegion { X = 45000, Radius = 1500, Kind = SpaceRegionKind.Radiation },
                },
            };
            foreach (var x in new[] { 0, 7000, 35000, 40000, 45000 })
                Assert.That(debris.SpawnPile(map, new Vector2(x, 0), new Vector2(x, 1000), 1), Is.Null);
            Assert.That(debris.ActiveCount, Is.Zero, "Rejected attempts must not allocate junk grids");
            var scrap = debris.SpawnPile(map, new Vector2(5000, 0), new Vector2(5000, 1000), 1);
            Assert.That(scrap, Is.Not.Null);
            Assert.That(em.HasComponent<SpaceScrapPileComponent>(scrap.Value), Is.True);
            var blueCount = 0;
            for (uint seed = 1; seed <= 12; seed++)
            {
                var spawned = debris.SpawnPile(map, new Vector2(14500 + seed * 60, 0), new Vector2(15000, 1000), seed);
                if (spawned is not { } uid) continue;
                Assert.That(em.HasComponent<SpaceBlueWreckComponent>(uid), Is.True,
                    "Only special blue wrecks may spawn in asteroid-only fields");
                Assert.That(em.HasComponent<SpaceScrapPileComponent>(uid), Is.False);
                blueCount++;
            }
            Assert.That(blueCount, Is.GreaterThan(0));
            var chromite = debris.SpawnPile(map, new Vector2(25000, 0), new Vector2(25000, 1000), 1);
            Assert.That(chromite, Is.Not.Null);
            Assert.That(em.HasComponent<SpaceChromiteAsteroidComponent>(chromite.Value), Is.True);
            Assert.That(em.HasComponent<SpaceScrapPileComponent>(chromite.Value), Is.False);
            em.DeleteEntity(map);
        });
        await pair.CleanReturnAsync();
    }
}
